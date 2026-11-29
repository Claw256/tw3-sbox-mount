using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// Interpreter: the reference IR interpreter (the numeric ground truth of the verify gate) and the DAG evaluator driven by its recorded values.
internal sealed class InterpEnv
{
	public int Seed = 0;
	public Dictionary<(int, int, int), double> CbFix = new();
	static double H( long x )
	{
		ulong z = (ulong)x * 0x9E3779B97F4A7C15UL + 0x1234567UL;
		z = ( z ^ ( z >> 30 ) ) * 0xBF58476D1CE4E5B9UL; z = ( z ^ ( z >> 27 ) ) * 0x94D049BB133111EBUL; z ^= z >> 31;
		return ( z >> 11 ) / (double)( 1UL << 53 );
	}
	public double Cb( int reg, int row, int comp, char t )
	{
		if ( CbFix.TryGetValue( (reg, row, comp), out var v ) ) return v;
		var h = H( Seed * 1000003L + reg * 7919L + row * 131L + comp );
		return t == 'i' ? Math.Floor( h * 8 ) : Fl( 0.05 + h * 1.9 );
	}
	public double In( int row, int comp, char t )
	{
		var h = H( Seed * 7777L + 500000 + row * 17L + comp );
		return t == 'i' ? Math.Floor( h * 2 ) : Fl( 0.1 + h * 0.8 );
	}
	public double Tex( int reg, int comp, double[] args )
	{
		double s = 0; for ( int i = 0; i < args.Length; i++ ) s += ( i + 1 ) * 0.37 * ( double.IsFinite( args[i] ) ? Math.Min( Math.Max( args[i], -50 ), 50 ) : 0 );
		var h = H( Seed * 31L + reg * 101L + comp * 13L );
		return Fl( 0.5 + 0.45 * Math.Sin( 6.0 * h + s * 0.9 ) );
	}
	public double Leaf( int ssa ) => Fl( 0.1 + H( Seed * 99L + ssa ) * 0.8 );
}

internal sealed class InterpResult
{
	public Dictionary<int, double[]> Vals = new();
	public Dictionary<int, string> Taken = new();
	public Dictionary<(int Row, int Comp), double> Outputs = new();
	public string Aborted = "";
}

internal sealed class DagEvaluator
{
	readonly InterpEnv env; readonly InterpResult rr; readonly Dictionary<ExprNode, double> memo = new();
	public DagEvaluator( InterpEnv e, InterpResult r ) { env = e; rr = r; }
	public double Eval( ExprNode n )
	{
		if ( memo.TryGetValue( n, out var v ) ) return v;
		switch ( n.K )
		{
			case "c": v = n.V; break;
			case "cb": v = env.Cb( n.Cls, n.R, (int)n.V, n.T ); break;
			case "in": v = env.In( n.R, (int)n.V, n.T ); break;
			case "tex": v = env.Tex( n.Cls, (int)n.V, n.A.Select( Eval ).ToArray() ); break;
			case "leaf": v = rr.Vals.TryGetValue( n.R, out var lv ) ? lv[Math.Min( (int)n.V, lv.Length - 1 )] : double.NaN; break;
			case "phi":
			{
				var preds = n.S.Split( ',' );
				rr.Taken.TryGetValue( n.R, out var tp );
				var k = Array.IndexOf( preds, tp );
				v = k < 0 ? double.NaN : Eval( n.A[k] );
				break;
			}
			default:
				if ( n.S == "select" ) { v = Eval( n.A[0] ) != 0 ? Eval( n.A[1] ) : Eval( n.A[2] ); break; }
				v = Sem( n.S, n.A.Select( Eval ).ToArray() ); break;
		}
		memo[n] = v;
		return v;
	}
}

internal static class Interpreter
{
	internal static InterpResult Interpret( IrFunction f, InterpEnv env, Tracer tr )
	{
		var rr = new InterpResult();
		var mem = new Dictionary<(int, int), double>();
		string cur = "0", prev = "";
		long steps = 0;
		double Val( string tok, string ty )
		{
			if ( IsRef( tok, out var id ) ) return rr.Vals.TryGetValue( id, out var v ) ? v[0] : double.NaN;
			return ParseLit( tok, TyChar( ty ) );
		}
		while ( true )
		{
			var list = f.Blocks[cur];
			// phis read the values at block entry
			var phiVals = new List<(IrInstruction, double)>();
			foreach ( var ins in list.Where( x => x.Op == "phi" ) )
			{
				var e = ins.Phi.FirstOrDefault( p => p.B == prev );
				phiVals.Add( (ins, e.V is null ? double.NaN : Val( e.V, ins.Ty )) );
				if ( e.V is not null ) rr.Taken[ins.Id] = prev;
			}
			foreach ( var (ins, v) in phiVals ) rr.Vals[ins.Id] = new[] { v };
			string? next = null;
			foreach ( var ins in list )
			{
				if ( ++steps > 3_000_000 ) { rr.Aborted = "step limit"; return rr; }
				if ( ins.Op == "phi" ) continue;
				if ( ins.Op == "br" )
				{
					var s = f.Succ[cur];
					if ( s.Count == 1 ) next = s[0];
					else { var m = Regex.Match( ins.Raw, @"^br i1 (\S+)," ); next = Val( m.Groups[1].Value.TrimEnd( ',' ), "i1" ) != 0 ? s[0] : s[1]; }
					break;
				}
				if ( ins.Op == "ret" ) return rr;
				double[] r = new[] { double.NaN };
				char t = TyChar( ins.Ty );
				switch ( ins.Op )
				{
					case "fadd": case "fsub": case "fmul": case "fdiv": case "frem": case "add": case "sub": case "mul": case "sdiv": case "udiv": case "srem": case "urem":
					case "and": case "or": case "xor": case "shl": case "lshr": case "ashr":
						r = new[] { Sem( ins.Op, new[] { Val( ins.A[0], ins.Ty ), Val( ins.A[1], ins.Ty ) } ) }; break;
					case "fneg": r = new[] { Sem( "neg", new[] { Val( ins.A[0], ins.Ty ) } ) }; break;
					case "fcmp": case "icmp": r = new[] { Sem( CmpOp( ins ), new[] { Val( ins.A[0], ins.Ty ), Val( ins.A[1], ins.Ty ) } ) }; break;
					case "select": r = new[] { Sem( "select", new[] { Val( ins.A[0], "i1" ), Val( ins.A[1], ins.Ty ), Val( ins.A[2], ins.Ty ) } ) }; break;
					case "uitofp": case "sitofp": case "fptosi": case "fptoui": case "zext": case "sext": case "trunc":
						r = new[] { Sem( ins.Op, new[] { Val( ins.A[0], ins.Pred ) } ) }; break;
					case "bitcast":
						r = new[] { TyChar( ins.Pred ) == t ? Val( ins.A[0], ins.Pred ) : Sem( t == 'i' ? "f2bits" : "bits2f", new[] { Val( ins.A[0], ins.Pred ) } ) }; break;
					case "extractvalue":
					{
						IsRef( ins.A[0], out var bid );
						r = rr.Vals.TryGetValue( bid, out var bv ) && ins.Idx < bv.Length ? new[] { bv[ins.Idx] } : new[] { 0.0 };
						break;
					}
					case "alloca": break;
					case "getelementptr":
					{
						// base %id, last index literal or ref -> pseudo pointer (arrayId, index)
						IsRef( ins.A[0], out var baseId );
						var ix = ins.Raw.Split( ',' ).Last().Trim().Split( ' ' ).Last();
						int idx = IsRef( ix, out var ixId ) ? (int)( rr.Vals.TryGetValue( ixId, out var iv ) ? iv[0] : 0 ) : int.Parse( ix );
						r = new[] { baseId * 1000.0 + idx };
						break;
					}
					case "store":
					{
						var m = Regex.Match( ins.Raw, @"^store \S+ (\S+), \S+ (%\d+)" );
						if ( m.Success ) { IsRef( m.Groups[2].Value, out var pid ); mem[( (int)( rr.Vals[pid][0] / 1000 ), (int)( rr.Vals[pid][0] % 1000 ) )] = Val( m.Groups[1].Value, "float" ); }
						continue;
					}
					case "load":
					{
						var m = Regex.Match( ins.Raw, @"^load \S+, \S+ (%\d+)" );
						if ( m.Success ) { IsRef( m.Groups[1].Value, out var pid ); mem.TryGetValue( ( (int)( rr.Vals[pid][0] / 1000 ), (int)( rr.Vals[pid][0] % 1000 ) ), out var mv ); r = new[] { mv }; }
						break;
					}
					case "call":
					{
						var c = ins.Callee;
						if ( c.StartsWith( "dx.op.loadInput" ) ) r = new[] { env.In( int.Parse( ins.A[1] ), int.Parse( ins.A[3] ), c.EndsWith( "i32" ) ? 'i' : 'f' ) };
						else if ( c.StartsWith( "dx.op.storeOutput" ) ) { rr.Outputs[( int.Parse( ins.A[1] ), int.Parse( ins.A[3] ) )] = Val( ins.A[4], ins.AT[4] ); continue; }
						else if ( c.Contains( "createHandle" ) || c.Contains( "annotateHandle" ) ) r = new[] { 0.0 };
						else if ( c.StartsWith( "dx.op.cbufferLoadLegacy" ) )
						{
							var h = HandleOf( f, ins.A[1] );
							int row = (int)Val( ins.A[2], "i32" );
							var ct = c.EndsWith( "i32" ) ? 'i' : 'f';
							r = Enumerable.Range( 0, 4 ).Select( k => env.Cb( h, row, k, ct ) ).ToArray();
						}
						else if ( Tracer.IsTexCall( ins ) )
						{
							var h = HandleOf( f, ins.A[1] );
							var args = Tracer.TexArgs( ins ).Select( k => Val( ins.A[k], ins.AT[k] ) ).ToArray();
							r = Enumerable.Range( 0, 4 ).Select( k => env.Tex( h, k, args ) ).Append( 0 ).ToArray();
						}
						else if ( c.StartsWith( "dx.op.rawBufferLoad" ) || c.StartsWith( "dx.op.bufferLoad" ) ) r = new[] { env.Leaf( ins.Id ), env.Leaf( ins.Id ), env.Leaf( ins.Id ), env.Leaf( ins.Id ), 0 };
						else
						{
							string? name = null;
							if ( ins.Dx.Length > 0 && DxNames.TryGetValue( ins.Dx, out var nm ) ) name = nm; else if ( DxOps.TryGetValue( ins.DxOp, out var nm2 ) ) name = nm2;
							if ( name is not null && ( c.StartsWith( "dx.op.unary" ) || c.StartsWith( "dx.op.binary" ) || c.StartsWith( "dx.op.tertiary" ) || c.StartsWith( "dx.op.dot" ) ) )
								r = new[] { Sem( name, ins.A.Skip( 1 ).Select( ( a, i ) => Val( a, ins.AT[i + 1] ) ).ToArray() ) };
							else r = new[] { env.Leaf( ins.Id ) };
						}
						break;
					}
					default: r = new[] { env.Leaf( ins.Id ) }; break;
				}
				if ( ins.Id >= 0 ) rr.Vals[ins.Id] = r;
			}
			if ( next is null ) { rr.Aborted = "fell off block " + cur; return rr; }
			prev = cur; cur = next;
		}
	}

	internal static int HandleOf( IrFunction f, string tok )
	{
		if ( !IsRef( tok, out var id ) || !f.ById.TryGetValue( id, out var h ) ) return -1;
		if ( h.Callee.Contains( "annotateHandle" ) ) return HandleOf( f, h.A[1] );
		if ( h.Callee.Contains( "createHandleFromBinding" ) )
		{
			if ( h.A[1].Contains( "zeroinitializer" ) ) return 0;
			var m = Regex.Match( h.A[1], @"\{ i32 (\d+)," );
			return m.Success ? int.Parse( m.Groups[1].Value ) : -1;
		}
		if ( h.Callee == "dx.op.createHandle" ) return IsRef( h.A[3], out _ ) ? -1 : int.Parse( h.A[3] );
		return -1;
	}
}
