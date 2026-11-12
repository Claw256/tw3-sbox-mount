using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// SelfCheck: numeric check of a just-written .expr.json against the IR interpreter (the 'check' line of shader-gen).
internal sealed class JsonExprEval
{
	readonly InterpEnv env; readonly InterpResult rr;
	readonly Dictionary<string, JsonElement> defs = new();
	readonly Dictionary<string, double> defMemo = new();
	public JsonExprEval( InterpEnv e, InterpResult r, JsonElement root )
	{
		env = e; rr = r;
		foreach ( var d in root.GetProperty( "defs" ).EnumerateArray() ) defs[d.GetProperty( "name" ).GetString()!] = d.GetProperty( "expr" );
	}

	static char TypeOf( JsonElement e ) => e.TryGetProperty( "t", out var t ) ? t.GetString()![0] : 'f';
	static int Comp( string c ) => c.Length > 0 ? "xyzwrgba".IndexOf( c[0] ) & 3 : 0;

	public double Eval( JsonElement e )
	{
		if ( e.TryGetProperty( "const", out var c ) )
			return c.ValueKind == JsonValueKind.String ? c.GetString() switch { "nan" => double.NaN, "inf" => double.PositiveInfinity, _ => double.NegativeInfinity } : c.GetDouble();
		if ( e.TryGetProperty( "ref", out var r ) )
		{
			var kind = r.GetProperty( "kind" ).GetString();
			var name = r.GetProperty( "name" ).GetString()!;
			var comp = Comp( r.GetProperty( "comp" ).GetString()! );
			char t = TypeOf( r );
			switch ( kind )
			{
				case "def":
					if ( !defMemo.TryGetValue( name, out var dv ) ) defMemo[name] = dv = Eval( defs[name] );
					return dv;
				case "param": return env.Cb( 4, r.GetProperty( "slot" ).GetInt32(), comp, t );
				case "global":
				{
					var m = Regex.Match( name, @"cb(\d+)\[(\d+)\]" );
					return env.Cb( int.Parse( m.Groups[1].Value ), int.Parse( m.Groups[2].Value ), comp, t );
				}
				case "interp": return env.In( r.GetProperty( "row" ).GetInt32(), comp, t );
				case "tex":
				{
					var args = e.GetProperty( "children" ).EnumerateArray().Select( Eval ).ToArray();
					return env.Tex( r.GetProperty( "reg" ).GetInt32(), comp, args );
				}
				default: // opaque
				{
					return rr.Vals.TryGetValue( r.GetProperty( "ssa" ).GetInt32(), out var lv ) ? lv[Math.Min( r.GetProperty( "idx" ).GetInt32(), lv.Length - 1 )] : double.NaN;
				}
			}
		}
		var op = e.GetProperty( "op" ).GetString()!;
		var kids = e.GetProperty( "children" ).EnumerateArray().Select( Eval ).ToArray();
		return Sem( op, kids );
	}
}

internal static class SelfCheck
{
	internal static string GenSelfCheck( ShaderModel m, string jsonPath, List<(int Idx, int Ssa)> colourDiscards, List<(int Idx, int Ssa)> maskDiscards, out double worstErr )
	{
		using var doc = JsonDocument.Parse( File.ReadAllBytes( jsonPath ), new JsonDocumentOptions { MaxDepth = 100000 } );
		var root = doc.RootElement;
		double worst = 0, worstDag = 0; int compared = 0, comps = 0, aborted = 0; worstErr = 0; var bad = new Dictionary<string, double>();
		var targets = root.GetProperty( "targets" );
		for ( int seed = 1; seed <= 6; seed++ )
		{
			var env = new InterpEnv { Seed = seed };
			var rr = Interpret( m.Ps, env, m.PsTracer );
			if ( rr.Aborted != "" ) { aborted++; continue; }
			var ev = new JsonExprEval( env, rr, root );
			var dag = new DagEvaluator( env, rr );
			foreach ( var t in m.Targets )
			{
				var tj = targets.GetProperty( t.Name );
				for ( int k = 0; k < 4; k++ )
				{
					if ( t.W[k] is null ) continue;
					double truth = rr.Outputs[(t.Row, k)];
					double got = ev.Eval( tj.GetProperty( "xyzw"[k].ToString() ) );
					double gotDag = dag.Eval( t.W[k]! );
					double errDag = double.IsNaN( truth ) && double.IsNaN( gotDag ) || truth == gotDag ? 0 : Math.Abs( truth - gotDag ) / ( 1e-3 + Math.Abs( truth ) );
					if ( double.IsNaN( errDag ) ) errDag = 1e9;
					worstDag = Math.Max( worstDag, errDag );
					double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
					if ( double.IsNaN( err ) ) err = 1e9;
					worst = Math.Max( worst, err ); compared++; if ( seed == 1 ) comps++;
					if ( err > 1e-5 ) bad[t.Name + "." + "xyzw"[k]] = Math.Max( bad.GetValueOrDefault( t.Name + "." + "xyzw"[k] ), err );
				}
			}
		}
		worstErr = worst;

		// kept discard conditions (colour tag and the folded 0x4023 mask pass) vs the interpreter's value of the same condition SSA
		double worstDiscard = 0; int discardCmp = 0, discardParts = 0; var badD = new List<string>();
		void DiscardCheck( ShaderModel mm, List<(int Idx, int Ssa)> ds, int jsonBase )
		{
			if ( ds.Count == 0 ) return;
			discardParts++;
			var dj = root.GetProperty( "discards" );
			for ( int seed = 1; seed <= 6; seed++ )
			{
				var env = new InterpEnv { Seed = seed };
				var rr = Interpret( mm.Ps, env, mm.PsTracer );
				if ( rr.Aborted != "" ) continue;
				var ev = new JsonExprEval( env, rr, root );
				foreach ( var (idx, ssa) in ds )
				{
					if ( ssa < 0 || !rr.Vals.TryGetValue( ssa, out var tv ) ) continue;
					double truth = tv[0], got = ev.Eval( dj[jsonBase + idx] );
					double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
					if ( double.IsNaN( err ) ) err = 1e9;
					worstDiscard = Math.Max( worstDiscard, err ); discardCmp++;
					if ( err > 1e-5 && badD.Count < 6 ) badD.Add( $"discard[{jsonBase + idx}] {err:E1}" );
				}
			}
		}
		DiscardCheck( m, colourDiscards, 0 );
		if ( m.Mask is not null ) DiscardCheck( m.Mask, maskDiscards, m.Discards.Count );

		return $"json round-trip vs IR interpreter: {comps} output components, {compared} comparisons, max rel err {worst:E2} (the tracer DAG itself vs the interpreter: {worstDag:E2})" + ( bad.Count > 0 ? "; components above 1e-5: " + string.Join( ", ", bad.Select( b => $"{b.Key} {b.Value:E1}" ) ) : "" )
			+ ( discardCmp > 0 ? $"; discard conditions: {discardCmp} comparisons, max rel err {worstDiscard:E2}" + ( badD.Count > 0 ? " (above 1e-5: " + string.Join( ", ", badD ) + ")" : "" ) : discardParts > 0 ? "; discard conditions: nothing compared" : "" )
			+ ( aborted > 0 ? $" ({aborted} interpreter runs aborted)" : "" );
	}
}
