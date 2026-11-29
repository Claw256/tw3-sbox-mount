using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// Tracer: symbolic backward evaluation of an IrFunction into an expression DAG of ExprNode (constant folding, hash-consing, memory modelling).
internal sealed class ExprNode
{
	public string K = "c";        // c, cb, in, tex, op, phi, leaf
	public string S = "";         // op name / names
	public double V;              // const value / component
	public int R;                 // cb row / input row / texture register / ssa for phi+leaf
	public int Cls;               // cb register / resource class
	public char T = 'f';
	public ExprNode[] A = Array.Empty<ExprNode>();
	public int Id;
	public string Key = "";
	public long Size;             // tree size (capped)
}

internal sealed class Tracer
{
	public IrFunction F;
	readonly Dictionary<string, ExprNode> pool = new();
	readonly Dictionary<int, ExprNode> memo = new();
	public IEnumerable<KeyValuePair<int, ExprNode>> Memo => memo;
	readonly HashSet<int> busy = new();
	readonly Dictionary<string, HashSet<string>> reach = new();
	readonly Dictionary<string, HashSet<string>> succReach = new();
	public bool UsedMemory;
	public Tracer( IrFunction f ) { F = f; }

	ExprNode Mk( string k, string s, double v, int r, int cls, char t, params ExprNode[] a )
	{
		var key = $"{k}|{s}|{v.ToString( "R", Inv )}|{r}|{cls}|{t}|{string.Join( ",", a.Select( x => x.Id ) )}";
		if ( pool.TryGetValue( key, out var n ) ) return n;
		long size = 1; foreach ( var x in a ) size = Math.Min( 1_000_000_000L, size + x.Size );
		n = new ExprNode { K = k, S = s, V = v, R = r, Cls = cls, T = t, A = a, Id = pool.Count + 1, Key = key, Size = size };
		pool[key] = n;
		return n;
	}

	public ExprNode Const( double v, char t ) => Mk( "c", "", t == 'f' ? (double)(float)v : v, 0, 0, t );
	static bool IsC( ExprNode n ) => n.K == "c";
	static bool IsC( ExprNode n, double v ) => n.K == "c" && n.V == v;

	public ExprNode Op( string op, char t, params ExprNode[] a )
	{
		// constant folding
		if ( a.All( IsC ) && op != "phi" && !float.IsNaN( (float)Sem( op, a.Select( x => x.V ).ToArray() ) ) ) return Const( Sem( op, a.Select( x => x.V ).ToArray() ), t );
		switch ( op )
		{
			case "fmad": return Op( "fadd", 'f', Op( "fmul", 'f', a[0], a[1] ), a[2] );
			case "fma": return Op( "fadd", 'f', Op( "fmul", 'f', a[0], a[1] ), a[2] );
			case "dot2": return Op( "fadd", 'f', Op( "fmul", 'f', a[0], a[2] ), Op( "fmul", 'f', a[1], a[3] ) );
			case "dot3": return Op( "fadd", 'f', Op( "fadd", 'f', Op( "fmul", 'f', a[0], a[3] ), Op( "fmul", 'f', a[1], a[4] ) ), Op( "fmul", 'f', a[2], a[5] ) );
			case "dot4": return Op( "fadd", 'f', Op( "fadd", 'f', Op( "fadd", 'f', Op( "fmul", 'f', a[0], a[4] ), Op( "fmul", 'f', a[1], a[5] ) ), Op( "fmul", 'f', a[2], a[6] ) ), Op( "fmul", 'f', a[3], a[7] ) );
			case "fadd":
				if ( IsC( a[0] ) && !IsC( a[1] ) ) return Op( "fadd", t, a[1], a[0] );
				if ( IsC( a[1], 0 ) ) return a[0];
				if ( a[1].K == "op" && a[1].S == "neg" ) return Op( "fsub", t, a[0], a[1].A[0] );
				if ( IsC( a[1] ) && a[0].K == "op" && a[0].S == "fadd" && IsC( a[0].A[1] ) ) return Op( "fadd", t, a[0].A[0], Const( Sem( "fadd", new[] { a[0].A[1].V, a[1].V } ), 'f' ) );
				if ( IsC( a[1] ) && a[0].K == "op" && a[0].S == "fsub" && IsC( a[0].A[1] ) ) return Op( "fadd", t, a[0].A[0], Const( a[1].V - a[0].A[1].V, 'f' ) );
				break;
			case "fsub":
				if ( IsC( a[1], 0 ) ) return a[0];
				if ( IsC( a[0], 0 ) ) return Op( "neg", t, a[1] );
				if ( IsC( a[1] ) ) return Op( "fadd", t, a[0], Const( -a[1].V, 'f' ) );
				if ( a[0] == a[1] ) return Const( 0, 'f' );
				break;
			case "neg":
				if ( a[0].K == "op" && a[0].S == "neg" ) return a[0].A[0];
				break;
			case "fmul":
				if ( IsC( a[0] ) && !IsC( a[1] ) ) return Op( "fmul", t, a[1], a[0] );
				if ( IsC( a[1], 1 ) ) return a[0];
				if ( IsC( a[1], 0 ) ) return Const( 0, 'f' );
				if ( IsC( a[1], -1 ) ) return Op( "neg", t, a[0] );
				if ( a[0].K == "op" && a[0].S == "neg" && !( a[1].K == "op" && a[1].S == "neg" ) ) return Op( "neg", t, Op( "fmul", t, a[0].A[0], a[1] ) );
				if ( IsC( a[1] ) && a[0].K == "op" && a[0].S == "fmul" && IsC( a[0].A[1] ) ) return Op( "fmul", t, a[0].A[0], Const( Sem( "fmul", new[] { a[0].A[1].V, a[1].V } ), 'f' ) );
				break;
			case "fdiv":
				if ( IsC( a[1], 1 ) ) return a[0];
				if ( IsC( a[0], 0 ) ) return Const( 0, 'f' );
				if ( IsC( a[1] ) && a[1].V != 0 ) return Op( "fmul", t, a[0], Const( 1.0 / a[1].V, 'f' ) );
				break;
			case "exp2":
				if ( a[0].K == "op" && a[0].S == "fmul" && IsC( a[0].A[1] ) && a[0].A[0].K == "op" && a[0].A[0].S == "log2" ) return Op( "pow", t, a[0].A[0].A[0], a[0].A[1] );
				break;
			case "sat":
				if ( a[0].K == "op" && a[0].S == "sat" ) return a[0];
				break;
			case "abs":
				if ( a[0].K == "op" && ( a[0].S == "abs" || a[0].S == "sat" ) ) return a[0];
				break;
			case "max": case "min":
				if ( a[0] == a[1] ) return a[0];
				break;
			case "select":
				if ( IsC( a[0] ) ) return a[0].V != 0 ? a[1] : a[2];
				if ( a[1] == a[2] ) return a[1];
				break;
			case "and": if ( t == 'b' ) { if ( IsC( a[0], 1 ) ) return a[1]; if ( IsC( a[1], 1 ) ) return a[0]; if ( IsC( a[0], 0 ) || IsC( a[1], 0 ) ) return Const( 0, 'b' ); } break;
			case "or": if ( t == 'b' ) { if ( IsC( a[0], 0 ) ) return a[1]; if ( IsC( a[1], 0 ) ) return a[0]; if ( IsC( a[0], 1 ) || IsC( a[1], 1 ) ) return Const( 1, 'b' ); } break;
		}
		return Mk( "op", op, 0, 0, 0, t, a );
	}

	(int Cls, int Lower, int Kind) Handle( string tok )
	{
		if ( !IsRef( tok, out var id ) || !F.ById.TryGetValue( id, out var h ) ) return (-1, -1, -1);
		if ( h.Callee.Contains( "annotateHandle" ) ) return Handle( h.A[1] );
		if ( h.Callee.Contains( "createHandleFromBinding" ) )
		{
			if ( h.A[1].Contains( "zeroinitializer" ) ) return (0, 0, 0);
			var m = Regex.Match( h.A[1], @"\{ i32 (\d+), i32 (\d+), i32 (\d+), i8 (\d+) \}" );
			return m.Success ? (int.Parse( m.Groups[4].Value ), int.Parse( m.Groups[1].Value ), 0) : (-1, -1, -1);
		}
		if ( h.Callee == "dx.op.createHandle" ) return (int.Parse( h.A[1] ), IsRef( h.A[3], out _ ) ? -1 : int.Parse( h.A[3] ), 0);
		return (-1, -1, -1);
	}

	public ExprNode Opnd( string tok, string ty )
	{
		if ( IsRef( tok, out var id ) ) return Of( id );
		var t = TyChar( ty );
		return Const( ParseLit( tok, t ), t );
	}

	public static int[] TexArgs( IrInstruction c )
	{
		var l = new List<int>();
		switch ( c.DxOp )
		{
			case 60: l.AddRange( new[] { 3, 4, 5, 6 } ); break;                            // sample
			case 61: l.AddRange( new[] { 3, 4, 5, 6, 10 } ); break;                        // sampleBias
			case 62: l.AddRange( new[] { 3, 4, 5, 6, 10 } ); break;                        // sampleLevel
			case 63: l.AddRange( new[] { 3, 4, 5, 6, 10, 11, 12, 13, 14, 15 } ); break;    // sampleGrad
			case 64: case 65: case 224: case 225: l.AddRange( new[] { 3, 4, 5, 6, 10 } ); break; // sampleCmp(+LevelZero)
			case 66: l.AddRange( new[] { 2, 3, 4, 5 } ); break;                            // textureLoad
			default: for ( int k = 2; k < c.A.Count; k++ ) l.Add( k ); break;
		}
		return l.Where( k => k < c.A.Count && c.A[k] != "undef" ).ToArray();
	}

	internal static readonly Dictionary<int, string> TexKinds = new() { [60] = "sample", [61] = "sampleBias", [62] = "sampleLevel", [63] = "sampleGrad", [64] = "sampleCmp", [65] = "sampleCmp", [66] = "load" };

	public static bool IsTexCall( IrInstruction c ) => c.Op == "call" && ( c.Callee.StartsWith( "dx.op.sample" ) || c.Callee.StartsWith( "dx.op.textureLoad" ) );

	// Loop unrolling (shader-dump only): the single loop of the shader (a header phi with a back edge) is evaluated Trip times;
	// header phis take their entry value in iteration 0 and the back-edge value of iteration k - 1 afterwards, and values used after
	// the loop are taken from the last iteration.
	public int Trip;
	HashSet<string>? loopBlocks;
	string loopHeader = "";
	int curIter = -1;
	readonly Dictionary<(int, int), ExprNode> memoLoop = new();

	public void SetupLoop( int trip )
	{
		Trip = trip;
		foreach ( var ins in F.All.Where( i => i.Op == "phi" ) )
		{
			var hi = F.Order.IndexOf( ins.Blk );
			var back = ins.Phi.Where( p => F.Order.IndexOf( p.B ) >= hi ).ToList();
			if ( back.Count == 0 ) continue;
			var latch = back.Max( p => F.Order.IndexOf( p.B ) );
			loopHeader = ins.Blk;
			loopBlocks = F.Order.Skip( hi ).Take( latch - hi + 1 ).ToHashSet();
			return;
		}
		Trip = 0;
	}

	ExprNode OfLoop( int id, IrInstruction ins )
	{
		int it = curIter >= 0 ? curIter : Trip - 1;
		if ( memoLoop.TryGetValue( (id, it), out var n ) ) return n;
		var save = curIter; curIter = it;
		try
		{
			if ( ins.Op == "phi" && ins.Blk == loopHeader )
			{
				var entry = ins.Phi.First( p => !loopBlocks!.Contains( p.B ) ); var back = ins.Phi.First( p => loopBlocks!.Contains( p.B ) );
				curIter = it == 0 ? -1 : it - 1;
				n = Opnd( it == 0 ? entry.V : back.V, ins.Ty );
			}
			else n = Build( ins );
		}
		finally { curIter = save; }
		memoLoop[(id, it)] = n;
		return n;
	}

	public ExprNode Of( int id )
	{
		if ( Trip > 0 && F.ById.TryGetValue( id, out var li ) && loopBlocks!.Contains( li.Blk ) ) return OfLoop( id, li );
		if ( memo.TryGetValue( id, out var n ) ) return n;
		if ( !F.ById.TryGetValue( id, out var ins ) ) return memo[id] = Mk( "leaf", "?undef" + id, 0, id, 0, 'f' );
		if ( !busy.Add( id ) ) return Mk( "leaf", "loop", 0, id, 0, TyChar( ins.Ty ) );
		try { n = Build( ins ); }
		finally { busy.Remove( id ); }
		memo[id] = n;
		return n;
	}

	HashSet<string> Reach( string from )
	{
		if ( reach.TryGetValue( from, out var s ) ) return s;
		s = new HashSet<string>();
		var st = new Stack<string>(); st.Push( from );
		while ( st.Count > 0 )
		{
			var b = st.Pop();
			if ( !s.Add( b ) ) continue;
			if ( F.Succ.TryGetValue( b, out var ns ) ) foreach ( var x in ns ) st.Push( x );
		}
		return reach[from] = s;
	}

	ExprNode BuildPhi( IrInstruction ins )
	{
		var t = TyChar( ins.Ty );
		// loop header phi: a predecessor is reachable from the phi's own block
		bool loop = ins.Phi.Any( p => p.B == ins.Blk || Reach( ins.Blk ).Contains( p.B ) && Reach( p.B ).Contains( ins.Blk ) && F.Order.IndexOf( p.B ) >= F.Order.IndexOf( ins.Blk ) );
		if ( loop ) return Mk( "leaf", "loop", 0, ins.Id, 0, t );
		var vals = ins.Phi.Select( p => Opnd( p.V, ins.Ty ) ).ToList();
		if ( vals.All( v => v == vals[0] ) ) return vals[0];
		if ( ins.Phi.Count == 2 )
		{
			var p1 = ins.Phi[0].B; var p2 = ins.Phi[1].B;
			IrInstruction? best = null; bool swap = false;
			foreach ( var (b, list) in F.Blocks )
			{
				var br = list.LastOrDefault();
				if ( br is null || br.Op != "br" || !F.Succ.TryGetValue( b, out var sc ) || sc.Count != 2 ) continue;
				bool Side( string target, string p ) => target == ins.Blk ? p == b : Reach( target ).Contains( p ) && ( p != b );
				bool a1 = Side( sc[0], p1 ), a2 = Side( sc[1], p2 ), b1 = Side( sc[1], p1 ), b2 = Side( sc[0], p2 );
				bool noA = !Side( sc[0], p2 ) || sc[0] == ins.Blk, noB = !Side( sc[1], p1 );
				if ( a1 && a2 && !b1 || false ) { if ( best is null || F.Order.IndexOf( b ) > F.Order.IndexOf( best.Blk ) ) { best = br; swap = false; } }
				else if ( b1 && b2 && !a1 ) { if ( best is null || F.Order.IndexOf( b ) > F.Order.IndexOf( best.Blk ) ) { best = br; swap = true; } }
				_ = noA; _ = noB;
			}
			if ( best is not null )
			{
				var m = Regex.Match( best.Raw, @"^br i1 (%\d+), label %(\d+), label %(\d+)$" );
				if ( m.Success )
				{
					var c = Opnd( m.Groups[1].Value, "i1" );
					// first successor taken when c is true: phi value for the pred on the true side
					return swap ? Op( "select", t, c, vals[1], vals[0] ) : Op( "select", t, c, vals[0], vals[1] );
				}
			}
		}
		return Mk( "phi", string.Join( ",", ins.Phi.Select( p => p.B ) ), 0, ins.Id, 0, t, vals.ToArray() );
	}

	// Memory model used by shader-dump only: loads from a constant array global become arr:NAME( index ); loads from a local array
	// at a constant index take the value of the single store to that slot (several different stores stay opaque).
	public bool ModelMemory;

	static string LoadType( IrInstruction ins ) { var m = Regex.Match( ins.Raw, @"^load (\S+)," ); return m.Success ? m.Groups[1].Value : "float"; }

	(string Base, string Idx)? Slot( string ptrTok )
	{
		if ( !IsRef( ptrTok, out var pid ) || !F.ById.TryGetValue( pid, out var g ) ) return null;
		if ( g.Op == "alloca" ) return ("%" + pid, "-");
		if ( g.Op != "getelementptr" ) return null;
		var m = Regex.Match( g.Raw, @"^getelementptr (?:inbounds )?\[\d+ x \S+\], \[\d+ x \S+\]\* (@""[^""]+""|@\w+|%\d+), i32 0(?:, i32 (\S+))?" );
		return m.Success ? (m.Groups[1].Value, m.Groups[2].Success ? m.Groups[2].Value : "-") : null;
	}

	ExprNode? BuildLoad( IrInstruction ins )
	{
		var m = Regex.Match( ins.Raw, @"^load (\S+), \S+ (%\d+)," );
		if ( !m.Success ) return null;
		var ty = m.Groups[1].Value; var t = TyChar( ty );
		var slot = Slot( m.Groups[2].Value );
		if ( slot is null ) return null;
		var (bs, ix) = slot.Value;
		if ( bs.StartsWith( "@" ) )
		{
			var nm = Regex.Match( bs, @"^@(?:""\\01\?)?(\w+)" );
			if ( !nm.Success ) return null;
			return Op( "arr:" + nm.Groups[1].Value, t, ix == "-" ? Const( 0, 'i' ) : Opnd( ix, "i32" ) );
		}
		if ( ix != "-" && IsRef( ix, out _ ) )
		{
			var iv = Opnd( ix, "i32" );
			if ( iv.K != "c" ) return null;
			ix = ( (long)iv.V ).ToString( Inv );
		}
		var vals = new List<ExprNode>();
		foreach ( var st in F.All.Where( i => i.Op == "store" ) )
		{
			var sm = Regex.Match( st.Raw, @"^store (\S+) (\S+), \S+ (%\d+)," );
			if ( !sm.Success ) continue;
			var s2 = Slot( sm.Groups[3].Value );
			if ( s2 is null || s2.Value.Base != bs || s2.Value.Idx != ix ) continue;
			vals.Add( Opnd( sm.Groups[2].Value, sm.Groups[1].Value ) );
		}
		return vals.Count > 0 && vals.All( v => v == vals[0] ) ? vals[0] : null;
	}

	ExprNode Build( IrInstruction ins )
	{
		var t = TyChar( ins.Ty );
		switch ( ins.Op )
		{
			case "fadd": case "fsub": case "fmul": case "fdiv": case "frem": case "add": case "sub": case "mul": case "sdiv": case "udiv": case "srem": case "urem":
			case "and": case "or": case "xor": case "shl": case "lshr": case "ashr":
				return Op( ins.Op, t, Opnd( ins.A[0], ins.Ty ), Opnd( ins.A[1], ins.Ty ) );
			case "fneg": return Op( "neg", t, Opnd( ins.A[0], ins.Ty ) );
			case "fcmp": case "icmp": return Op( CmpOp( ins ), 'b', Opnd( ins.A[0], ins.Ty ), Opnd( ins.A[1], ins.Ty ) );
			case "select": return Op( "select", t, Opnd( ins.A[0], "i1" ), Opnd( ins.A[1], ins.Ty ), Opnd( ins.A[2], ins.Ty ) );
			case "phi": return BuildPhi( ins );
			case "uitofp": case "sitofp": case "fptosi": case "fptoui": case "zext": case "sext": case "trunc":
				return Op( ins.Op, t, Opnd( ins.A[0], ins.Pred ) );
			case "bitcast":
				return TyChar( ins.Pred ) == t ? Opnd( ins.A[0], ins.Pred ) : Op( t == 'i' ? "f2bits" : "bits2f", t, Opnd( ins.A[0], ins.Pred ) );
			case "extractvalue":
			{
				if ( !IsRef( ins.A[0], out var bid ) || !F.ById.TryGetValue( bid, out var b ) ) return Mk( "leaf", "?extract", 0, ins.Id, 0, 'f' );
				if ( b.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) )
				{
					var h = Handle( b.A[1] );
					if ( IsRef( b.A[2], out _ ) )
					{
						if ( ModelMemory ) return Op( "cb" + h.Lower + "row", b.Callee.EndsWith( "i32" ) ? 'i' : 'f', Opnd( b.A[2], "i32" ), Const( ins.Idx, 'i' ) );
						return Mk( "leaf", "dynamic-cb-index", 0, ins.Id, 0, b.Callee.EndsWith( "i32" ) ? 'i' : 'f' );
					}
					return Mk( "cb", "", ins.Idx, int.Parse( b.A[2] ), h.Lower, b.Callee.EndsWith( "i32" ) ? 'i' : 'f' );
				}
				if ( IsTexCall( b ) )
				{
					var h = Handle( b.A[1] );
					var args = TexArgs( b ).Select( k => Opnd( b.A[k], b.AT[k] ) ).ToArray();
					if ( ins.Idx > 3 ) return Const( 0, 'i' );
					char texTy = b.Callee.EndsWith( ".i32" ) ? 'i' : 'f';
					return Mk( "tex", TexKinds.GetValueOrDefault( b.DxOp, "tex" + b.DxOp ), ins.Idx, 0, h.Lower, texTy, args );
				}
				if ( b.Callee.StartsWith( "dx.op.getDimensions" ) )
				{
					var h = Handle( b.A[1] );
					return Mk( "op", "texdim", ins.Idx, 0, h.Lower, 'i' );
				}
				if ( b.Callee.StartsWith( "dx.op.rawBufferLoad" ) || b.Callee.StartsWith( "dx.op.bufferLoad" ) )
				{
					var h = Handle( b.A[1] );
					return Mk( "leaf", $"buf(t{h.Lower})", ins.Idx, ins.Id, 0, 'i' );
				}
				return Mk( "leaf", "?extract:" + b.Callee, ins.Idx, ins.Id, 0, 'f' );
			}
			case "call":
			{
				if ( ins.Callee.StartsWith( "dx.op.loadInput" ) )
				{
					int row = int.Parse( ins.A[1] ); int comp = int.Parse( ins.A[3] );
					return Mk( "in", row < F.In.Count ? F.In[row] : "in" + row, comp, row, 0, ins.Callee.EndsWith( "i32" ) ? 'i' : 'f' );
				}
				string? name = null;
				if ( ins.Dx.Length > 0 && DxNames.TryGetValue( ins.Dx, out var nm ) ) name = nm;
				else if ( DxOps.TryGetValue( ins.DxOp, out var nm2 ) ) name = nm2;
				if ( name is not null && ins.Callee.StartsWith( "dx.op.unary" ) || name is not null && ins.Callee.StartsWith( "dx.op.binary" ) || name is not null && ins.Callee.StartsWith( "dx.op.tertiary" ) || name is not null && ins.Callee.StartsWith( "dx.op.dot" ) || name is not null && ins.Callee.StartsWith( "dx.op.quaternary" ) )
					return Op( name, t, ins.A.Skip( 1 ).Select( ( a, i ) => Opnd( a, ins.AT[i + 1] ) ).ToArray() );
				return Mk( "leaf", ins.Dx.Length > 0 ? ins.Dx : ins.Callee, 0, ins.Id, 0, t );
			}
			case "load" when ModelMemory:
			{
				var r = BuildLoad( ins );
				if ( r is not null ) return r;
				UsedMemory = true;
				return Mk( "leaf", "?load", 0, ins.Id, 0, TyChar( LoadType( ins ) ) );
			}
			default:
				UsedMemory = true;
				return Mk( "leaf", "?" + ins.Op, 0, ins.Id, 0, TyChar( ins.Ty ) );
		}
	}
}

