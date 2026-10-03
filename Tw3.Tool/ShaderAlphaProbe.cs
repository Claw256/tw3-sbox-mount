using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

/// <summary>
/// Recovers the alpha (and a colour term) a forward pixel shader writes, as an algebraic expression in material parameter names,
/// texture samples, interpolants and engine globals. Pipeline: material graph -> metadata record (tag 1 forward pass) -> pixel shader
/// key -> DXBC from shaderdx12_0.cache -> dxc -dumpbin (LLVM IR text) -> small IR parser -> symbolic backward trace with constant folding.
/// Commands: shader-alpha, shader-alpha-sweep, shader-alpha-verify. Temporary files live in the scratchpad, never in the repo.
/// </summary>
static class ShaderAlphaProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	const string Dxc = @"C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\dxc.exe";
	const string CachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\shaderdx12_0.cache";
	static readonly string Scratch = Environment.GetEnvironmentVariable( "TW3_SCRATCH" ) ?? @"C:\Users\Rexami\AppData\Local\Temp\claude\C--Users-Rexami-Documents-s-box-projects-tw3-mount\6fc87ddf-0881-4285-903a-6b44c03efa73\scratchpad";
	static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	// ======================================================================================================== IR model

	sealed class Ins
	{
		public int Id = -1;
		public string Op = "";          // fadd, call, extractvalue, phi, select, br, ...
		public string Callee = "";      // for call: dx.op.unary.f32 ...
		public string Ty = "";          // result / operand type token
		public List<string> A = new();  // operand tokens (%N or literal); for call: args
		public List<string> AT = new(); // operand type tokens (call args)
		public string Blk = "0";
		public string Dx = "";          // dx op name taken from the disassembly comment (FMad, Saturate ...)
		public int DxOp = -1;
		public int Idx;                 // extractvalue index
		public List<(string V, string B)> Phi = new();
		public string Pred = "";        // cmp predicate / cast target
		public string Raw = "";
	}

	sealed class Fn
	{
		public List<Ins> All = new();
		public Dictionary<int, Ins> ById = new();
		public List<string> Order = new();
		public Dictionary<string, List<Ins>> Blocks = new();
		public Dictionary<string, List<string>> Succ = new();
		public List<string> In = new();              // input signature element names (name+index), by element row
		public List<(string Name, int Index)> Out = new();
		public string Text = "";
	}

	static readonly HashSet<string> Flags = new() { "fast", "nnan", "ninf", "nsz", "arcp", "contract", "afn", "reassoc", "nuw", "nsw", "exact", "inbounds" };

	static List<string> SplitTop( string s )
	{
		var r = new List<string>();
		int depth = 0, start = 0;
		for ( int i = 0; i < s.Length; i++ )
		{
			char c = s[i];
			if ( c == '{' || c == '(' || c == '[' ) depth++;
			else if ( c == '}' || c == ')' || c == ']' ) depth--;
			else if ( c == ',' && depth == 0 ) { r.Add( s[start..i].Trim() ); start = i + 1; }
		}
		if ( s[start..].Trim().Length > 0 ) r.Add( s[start..].Trim() );
		return r;
	}

	static Fn ParseIr( string text )
	{
		var f = new Fn { Text = text };
		var lines = text.Split( '\n' );
		// signatures (first Input / Output table of the file header)
		int li = 0;
		void Table( string header, Action<string, int> add )
		{
			for ( ; li < lines.Length; li++ )
				if ( lines[li].StartsWith( header ) )
				{
					bool sep = false;
					for ( li += 1; li < lines.Length; li++ )
					{
						if ( !sep ) { if ( lines[li].StartsWith( "; ----" ) ) sep = true; else if ( lines[li].StartsWith( "; Input" ) || lines[li].StartsWith( "; Output" ) ) break; continue; }
						var m = Regex.Match( lines[li], @"^;\s+([A-Za-z_]\w*)\s+(\d+)\s+\w+\s+(\d+|NA)\s+" );
						if ( m.Success ) add( m.Groups[1].Value, int.Parse( m.Groups[2].Value ) ); else break;
					}
					return;
				}
		}
		Table( "; Input signature:", ( n, i ) => f.In.Add( n + i ) );
		Table( "; Output signature:", ( n, i ) => f.Out.Add( (n, i) ) );

		bool inFn = false;
		string blk = "0";
		for ( int n = 0; n < lines.Length; n++ )
		{
			var line = lines[n].TrimEnd( '\r' );
			if ( !inFn ) { if ( line.StartsWith( "define void @ps_main" ) ) { inFn = true; f.Order.Add( "0" ); f.Blocks["0"] = new(); } continue; }
			if ( line.StartsWith( "}" ) ) break;
			var lm = Regex.Match( line, @"^; <label>:(\d+)" );
			if ( lm.Success ) { blk = lm.Groups[1].Value; f.Order.Add( blk ); f.Blocks[blk] = new(); continue; }
			if ( line.TrimStart().StartsWith( ";" ) || line.Trim().Length == 0 ) continue;
			var ins = ParseIns( line, blk );
			f.All.Add( ins );
			f.Blocks[blk].Add( ins );
			if ( ins.Id >= 0 ) f.ById[ins.Id] = ins;
			if ( ins.Op == "br" )
			{
				var l = new List<string>();
				foreach ( var m in Regex.Matches( ins.Raw, @"label %(\d+)" ).Cast<Match>() ) l.Add( m.Groups[1].Value );
				f.Succ[blk] = l;
			}
		}
		return f;
	}

	static Ins ParseIns( string line, string blk )
	{
		var ins = new Ins { Blk = blk };
		var l = line.Trim();
		string comment = "";
		int sc = l.IndexOf( ';' );
		if ( sc >= 0 ) { comment = l[( sc + 1 )..].Trim(); l = l[..sc].Trim(); }
		// Raw is set after the result prefix is removed
		var m = Regex.Match( l, @"^%(\d+) = (.*)$" );
		if ( m.Success ) { ins.Id = int.Parse( m.Groups[1].Value ); l = m.Groups[2].Value; }
		ins.Raw = l;
		var sp = l.IndexOf( ' ' );
		ins.Op = sp < 0 ? l : l[..sp];
		string rest = sp < 0 ? "" : l[( sp + 1 )..].Trim();
		switch ( ins.Op )
		{
			case "call":
			{
				var cm = Regex.Match( rest, @"^(\S+)\s+@([\w.]+)\((.*)\)$" );
				if ( !cm.Success ) { ins.Op = "?call"; break; }
				ins.Ty = cm.Groups[1].Value;
				ins.Callee = cm.Groups[2].Value;
				foreach ( var a in SplitTop( cm.Groups[3].Value ) )
				{
					if ( a.Contains( '{' ) || a.Contains( "zeroinitializer" ) ) { ins.A.Add( a ); ins.AT.Add( "bind" ); continue; }
					var t = a.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
					ins.A.Add( t[^1] ); ins.AT.Add( t[0] );
				}
				var nm = Regex.Match( comment, @"^(\w+)\(" );
				if ( nm.Success ) ins.Dx = nm.Groups[1].Value;
				if ( ins.A.Count > 0 && int.TryParse( ins.A[0], out var dxo ) ) ins.DxOp = dxo;
				break;
			}
			case "extractvalue":
			{
				var em = Regex.Match( rest, @"^\S+\s+(%\d+), (\d+)$" );
				if ( em.Success ) { ins.A.Add( em.Groups[1].Value ); ins.Idx = int.Parse( em.Groups[2].Value ); } else ins.Op = "?extractvalue";
				break;
			}
			case "phi":
			{
				var pm = Regex.Match( rest, @"^(\S+)\s+(.*)$" );
				ins.Ty = pm.Groups[1].Value;
				foreach ( Match e in Regex.Matches( pm.Groups[2].Value, @"\[\s*([^,\]]+?),\s*%(\d+)\s*\]" ) ) ins.Phi.Add( (e.Groups[1].Value.Trim(), e.Groups[2].Value) );
				break;
			}
			case "br": break;
			case "ret": break;
			case "select":
			{
				var toks = SplitTop( StripFlags( rest ) );
				// i1 %c, float %a, float %b
				ins.A.Add( LastTok( toks[0] ) ); ins.A.Add( LastTok( toks[1] ) ); ins.A.Add( LastTok( toks[2] ) );
				ins.Ty = FirstTok( toks[1] );
				break;
			}
			case "uitofp": case "sitofp": case "fptosi": case "fptoui": case "bitcast": case "zext": case "sext": case "trunc": case "fpext": case "fptrunc":
			{
				var cm = Regex.Match( rest, @"^(\S+)\s+(\S+)\s+to\s+(\S+)$" );
				if ( !cm.Success ) { ins.Op = "?" + ins.Op; break; }
				ins.Ty = cm.Groups[3].Value; ins.Pred = cm.Groups[1].Value; ins.A.Add( cm.Groups[2].Value );
				break;
			}
			case "fcmp": case "icmp":
			{
				var toks = StripFlags( rest ).Split( ' ', 3, StringSplitOptions.RemoveEmptyEntries );
				ins.Pred = toks[0]; ins.Ty = toks[1];
				var ops = SplitTop( toks[2] );
				ins.A.Add( ops[0] ); ins.A.Add( ops[1] );
				break;
			}
			case "fadd": case "fsub": case "fmul": case "fdiv": case "frem": case "add": case "sub": case "mul": case "sdiv": case "udiv": case "srem": case "urem":
			case "and": case "or": case "xor": case "shl": case "lshr": case "ashr":
			{
				var toks = StripFlags( rest ).Split( ' ', 2, StringSplitOptions.RemoveEmptyEntries );
				ins.Ty = toks[0];
				var ops = SplitTop( toks[1] );
				ins.A.Add( ops[0] ); ins.A.Add( ops[1] );
				break;
			}
			case "fneg":
			{
				var toks = StripFlags( rest ).Split( ' ', 2, StringSplitOptions.RemoveEmptyEntries );
				ins.Ty = toks[0]; ins.A.Add( toks[1] );
				break;
			}
			default:
				foreach ( Match r in Regex.Matches( rest, @"%(\d+)" ) ) ins.A.Add( "%" + r.Groups[1].Value );
				ins.Ty = "?";
				break;
		}
		return ins;
	}

	static string StripFlags( string s )
	{
		while ( true )
		{
			var sp = s.IndexOf( ' ' );
			if ( sp > 0 && Flags.Contains( s[..sp] ) ) s = s[( sp + 1 )..]; else return s;
		}
	}
	static string LastTok( string s ) => s.Split( ' ', StringSplitOptions.RemoveEmptyEntries )[^1];
	static string FirstTok( string s ) => s.Split( ' ', StringSplitOptions.RemoveEmptyEntries )[0];

	static bool IsRef( string t, out int id ) { id = 0; return t.Length > 1 && t[0] == '%' && int.TryParse( t.AsSpan( 1 ), out id ); }

	static char TyChar( string ty ) => ty switch { "float" or "half" or "double" => 'f', "i1" => 'b', _ => 'i' };

	static double ParseLit( string tok, char t )
	{
		if ( tok == "undef" || tok == "zeroinitializer" ) return 0;
		if ( tok == "true" ) return 1;
		if ( tok == "false" ) return 0;
		if ( tok.StartsWith( "0x" ) ) return (double)(float)BitConverter.Int64BitsToDouble( long.Parse( tok.AsSpan( 2 ), NumberStyles.HexNumber, Inv ) );
		if ( t == 'f' ) return (double)(float)double.Parse( tok, Inv );
		return (double)long.Parse( tok, Inv );
	}

	// ======================================================================================================== semantics (shared by interpreter and folding)

	static float Fl( double d ) => (float)d;
	static double B( bool b ) => b ? 1.0 : 0.0;

	static readonly Dictionary<string, string> DxNames = new()
	{
		["FAbs"] = "abs", ["Saturate"] = "sat", ["Cos"] = "cos", ["Sin"] = "sin", ["Tan"] = "tan", ["Acos"] = "acos", ["Asin"] = "asin", ["Atan"] = "atan",
		["Hcos"] = "cosh", ["Hsin"] = "sinh", ["Htan"] = "tanh", ["Exp"] = "exp2", ["Frc"] = "frac", ["Log"] = "log2", ["Sqrt"] = "sqrt", ["Rsqrt"] = "rsqrt",
		["Round_ne"] = "round", ["Round_ni"] = "floor", ["Round_pi"] = "ceil", ["Round_z"] = "ftrunc", ["FMax"] = "max", ["FMin"] = "min",
		["IMax"] = "imax", ["IMin"] = "imin", ["UMax"] = "umax", ["UMin"] = "umin", ["FMad"] = "fmad", ["Fma"] = "fma", ["IMad"] = "imad", ["UMad"] = "umad",
		["Dot2"] = "dot2", ["Dot3"] = "dot3", ["Dot4"] = "dot4", ["Countbits"] = "countbits", ["FirstbitLo"] = "firstbitlo", ["FirstbitHi"] = "firstbithi",
		["DerivCoarseX"] = "ddx", ["DerivCoarseY"] = "ddy", ["DerivFineX"] = "ddx", ["DerivFineY"] = "ddy",
	};
	static readonly Dictionary<int, string> DxOps = new()
	{
		[6] = "abs", [7] = "sat", [12] = "cos", [13] = "sin", [14] = "tan", [15] = "acos", [16] = "asin", [17] = "atan", [18] = "cosh", [19] = "sinh", [20] = "tanh",
		[21] = "exp2", [22] = "frac", [23] = "log2", [24] = "sqrt", [25] = "rsqrt", [26] = "round", [27] = "floor", [28] = "ceil", [29] = "ftrunc",
		[35] = "max", [36] = "min", [37] = "imax", [38] = "imin", [39] = "umax", [40] = "umin", [46] = "fmad", [47] = "fma", [48] = "imad", [49] = "umad",
		[54] = "dot2", [55] = "dot3", [56] = "dot4",
	};

	static double Sem( string op, double[] a )
	{
		float F0() => (float)a[0];
		float F1() => (float)a[1];
		switch ( op )
		{
			case "fadd": return Fl( F0() + F1() );
			case "fsub": return Fl( F0() - F1() );
			case "fmul": return Fl( F0() * F1() );
			case "fdiv": return Fl( F0() / F1() );
			case "frem": return Fl( F0() % F1() );
			case "neg": return Fl( -F0() );
			case "pow": return Fl( MathF.Pow( F0(), F1() ) );
			case "sat": { var x = F0(); return float.IsNaN( x ) ? 0 : Math.Min( Math.Max( x, 0f ), 1f ); }
			case "abs": return Fl( MathF.Abs( F0() ) );
			case "sqrt": return Fl( MathF.Sqrt( F0() ) );
			case "rsqrt": return Fl( 1f / MathF.Sqrt( F0() ) );
			case "exp2": return Fl( MathF.Pow( 2f, F0() ) );
			case "log2": return Fl( MathF.Log2( F0() ) );
			case "frac": return Fl( F0() - MathF.Floor( F0() ) );
			case "floor": return Fl( MathF.Floor( F0() ) );
			case "ceil": return Fl( MathF.Ceiling( F0() ) );
			case "ftrunc": return Fl( MathF.Truncate( F0() ) );
			case "round": return Fl( MathF.Round( F0(), MidpointRounding.ToEven ) );
			case "sin": return Fl( MathF.Sin( F0() ) );
			case "cos": return Fl( MathF.Cos( F0() ) );
			case "tan": return Fl( MathF.Tan( F0() ) );
			case "asin": return Fl( MathF.Asin( F0() ) );
			case "acos": return Fl( MathF.Acos( F0() ) );
			case "atan": return Fl( MathF.Atan( F0() ) );
			case "sinh": return Fl( MathF.Sinh( F0() ) );
			case "cosh": return Fl( MathF.Cosh( F0() ) );
			case "tanh": return Fl( MathF.Tanh( F0() ) );
			case "max": return float.IsNaN( F0() ) ? a[1] : float.IsNaN( F1() ) ? a[0] : Fl( MathF.Max( F0(), F1() ) );
			case "min": return float.IsNaN( F0() ) ? a[1] : float.IsNaN( F1() ) ? a[0] : Fl( MathF.Min( F0(), F1() ) );
			case "fmad": return Fl( Fl( F0() * F1() ) + (float)a[2] );
			case "fma": return Fl( MathF.FusedMultiplyAdd( F0(), F1(), (float)a[2] ) );
			case "dot2": return Fl( Fl( F0() * (float)a[2] ) + Fl( F1() * (float)a[3] ) );
			case "dot3": return Fl( Fl( Fl( F0() * (float)a[3] ) + Fl( F1() * (float)a[4] ) ) + Fl( (float)a[2] * (float)a[5] ) );
			case "dot4": return Fl( Fl( Fl( Fl( F0() * (float)a[4] ) + Fl( F1() * (float)a[5] ) ) + Fl( (float)a[2] * (float)a[6] ) ) + Fl( (float)a[3] * (float)a[7] ) );
			case "select": return a[0] != 0 ? a[1] : a[2];
			case "olt": return B( F0() < F1() );
			case "ogt": return B( F0() > F1() );
			case "oge": return B( F0() >= F1() );
			case "ole": return B( F0() <= F1() );
			case "oeq": return B( F0() == F1() );
			case "one": return B( F0() != F1() && !float.IsNaN( F0() ) && !float.IsNaN( F1() ) );
			case "ord": return B( !float.IsNaN( F0() ) && !float.IsNaN( F1() ) );
			case "uno": return B( float.IsNaN( F0() ) || float.IsNaN( F1() ) );
			case "ult": return B( !( F0() >= F1() ) );
			case "ugt": return B( !( F0() <= F1() ) );
			case "uge": return B( !( F0() < F1() ) );
			case "ule": return B( !( F0() > F1() ) );
			case "ueq": return B( !( F0() != F1() ) );
			case "une": return B( F0() != F1() || float.IsNaN( F0() ) || float.IsNaN( F1() ) );
			case "i:eq": return B( (long)a[0] == (long)a[1] );
			case "i:ne": return B( (long)a[0] != (long)a[1] );
			case "i:slt": return B( (int)(long)a[0] < (int)(long)a[1] );
			case "i:sle": return B( (int)(long)a[0] <= (int)(long)a[1] );
			case "i:sgt": return B( (int)(long)a[0] > (int)(long)a[1] );
			case "i:sge": return B( (int)(long)a[0] >= (int)(long)a[1] );
			case "i:ult": return B( (uint)(long)a[0] < (uint)(long)a[1] );
			case "i:ule": return B( (uint)(long)a[0] <= (uint)(long)a[1] );
			case "i:ugt": return B( (uint)(long)a[0] > (uint)(long)a[1] );
			case "i:uge": return B( (uint)(long)a[0] >= (uint)(long)a[1] );
			case "add": return (int)unchecked( (int)(long)a[0] + (int)(long)a[1] );
			case "sub": return (int)unchecked( (int)(long)a[0] - (int)(long)a[1] );
			case "mul": return (int)unchecked( (int)(long)a[0] * (int)(long)a[1] );
			case "sdiv": return (int)(long)a[1] == 0 ? 0 : (int)unchecked( (int)(long)a[0] / (int)(long)a[1] );
			case "udiv": return (uint)(long)a[1] == 0 ? 0 : (int)unchecked( (uint)(long)a[0] / (uint)(long)a[1] );
			case "srem": return (int)(long)a[1] == 0 ? 0 : (int)unchecked( (int)(long)a[0] % (int)(long)a[1] );
			case "urem": return (uint)(long)a[1] == 0 ? 0 : (int)unchecked( (uint)(long)a[0] % (uint)(long)a[1] );
			case "and": return (int)( (int)(long)a[0] & (int)(long)a[1] );
			case "or": return (int)( (int)(long)a[0] | (int)(long)a[1] );
			case "xor": return (int)( (int)(long)a[0] ^ (int)(long)a[1] );
			case "shl": return (int)unchecked( (int)(long)a[0] << ( (int)(long)a[1] & 31 ) );
			case "lshr": return (int)unchecked( (uint)(long)a[0] >> ( (int)(long)a[1] & 31 ) );
			case "ashr": return (int)unchecked( (int)(long)a[0] >> ( (int)(long)a[1] & 31 ) );
			case "imax": return Math.Max( (int)(long)a[0], (int)(long)a[1] );
			case "imin": return Math.Min( (int)(long)a[0], (int)(long)a[1] );
			case "umax": return Math.Max( (uint)(long)a[0], (uint)(long)a[1] );
			case "umin": return Math.Min( (uint)(long)a[0], (uint)(long)a[1] );
			case "imad": return (int)unchecked( (int)(long)a[0] * (int)(long)a[1] + (int)(long)a[2] );
			case "umad": return (int)unchecked( (uint)(long)a[0] * (uint)(long)a[1] + (uint)(long)a[2] );
			case "countbits": return BitOperations.PopCount( (uint)(long)a[0] );
			case "firstbitlo": { var v = (uint)(long)a[0]; return v == 0 ? -1 : BitOperations.TrailingZeroCount( v ); }
			case "firstbithi": { var v = (uint)(long)a[0]; return v == 0 ? -1 : 31 - BitOperations.LeadingZeroCount( v ); }
			case "uitofp": return Fl( (float)(uint)(long)a[0] );
			case "sitofp": return Fl( (float)(int)(long)a[0] );
			case "fptosi": { var x = F0(); return float.IsNaN( x ) ? 0 : (int)Math.Clamp( MathF.Truncate( x ), int.MinValue, int.MaxValue ); }
			case "fptoui": { var x = F0(); return float.IsNaN( x ) ? 0 : (int)(uint)Math.Clamp( MathF.Truncate( x ), 0f, uint.MaxValue ); }
			case "f2bits": return BitConverter.SingleToInt32Bits( F0() );
			case "bits2f": return Fl( BitConverter.Int32BitsToSingle( (int)(long)a[0] ) );
			case "zext": return a[0] < 0 ? (double)(uint)(long)a[0] : a[0];
			case "sext": case "trunc": case "mov": return a[0];
		}
		return double.NaN;
	}

	static string CmpOp( Ins i ) => i.Op == "icmp" ? "i:" + i.Pred : i.Pred;

	// ======================================================================================================== symbolic nodes

	sealed class N
	{
		public string K = "c";        // c, cb, in, tex, op, phi, leaf
		public string S = "";         // op name / names
		public double V;              // const value / component
		public int R;                 // cb row / input row / texture register / ssa for phi+leaf
		public int Cls;               // cb register / resource class
		public char T = 'f';
		public N[] A = Array.Empty<N>();
		public int Id;
		public string Key = "";
		public long Size;             // tree size (capped)
	}

	sealed class Tracer
	{
		public Fn F;
		readonly Dictionary<string, N> pool = new();
		readonly Dictionary<int, N> memo = new();
		public IEnumerable<KeyValuePair<int, N>> Memo => memo;
		readonly HashSet<int> busy = new();
		readonly Dictionary<string, HashSet<string>> reach = new();
		readonly Dictionary<string, HashSet<string>> succReach = new();
		public bool UsedMemory;
		public Tracer( Fn f ) { F = f; }

		N Mk( string k, string s, double v, int r, int cls, char t, params N[] a )
		{
			var key = $"{k}|{s}|{v.ToString( "R", Inv )}|{r}|{cls}|{t}|{string.Join( ",", a.Select( x => x.Id ) )}";
			if ( pool.TryGetValue( key, out var n ) ) return n;
			long size = 1; foreach ( var x in a ) size = Math.Min( 1_000_000_000L, size + x.Size );
			n = new N { K = k, S = s, V = v, R = r, Cls = cls, T = t, A = a, Id = pool.Count + 1, Key = key, Size = size };
			pool[key] = n;
			return n;
		}

		public N Const( double v, char t ) => Mk( "c", "", t == 'f' ? (double)(float)v : v, 0, 0, t );
		static bool IsC( N n ) => n.K == "c";
		static bool IsC( N n, double v ) => n.K == "c" && n.V == v;

		public N Op( string op, char t, params N[] a )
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

		public N Opnd( string tok, string ty )
		{
			if ( IsRef( tok, out var id ) ) return Of( id );
			var t = TyChar( ty );
			return Const( ParseLit( tok, t ), t );
		}

		public static int[] TexArgs( Ins c )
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

		static readonly Dictionary<int, string> TexKinds = new() { [60] = "sample", [61] = "sampleBias", [62] = "sampleLevel", [63] = "sampleGrad", [64] = "sampleCmp", [65] = "sampleCmp", [66] = "load" };

		public static bool IsTexCall( Ins c ) => c.Op == "call" && ( c.Callee.StartsWith( "dx.op.sample" ) || c.Callee.StartsWith( "dx.op.textureLoad" ) );

		public N Of( int id )
		{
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

		N BuildPhi( Ins ins )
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
				Ins? best = null; bool swap = false;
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

		N Build( Ins ins )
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
						if ( IsRef( b.A[2], out _ ) ) return Mk( "leaf", "dynamic-cb-index", 0, ins.Id, 0, b.Callee.EndsWith( "i32" ) ? 'i' : 'f' );
						return Mk( "cb", "", ins.Idx, int.Parse( b.A[2] ), h.Lower, b.Callee.EndsWith( "i32" ) ? 'i' : 'f' );
					}
					if ( IsTexCall( b ) )
					{
						var h = Handle( b.A[1] );
						var args = TexArgs( b ).Select( k => Opnd( b.A[k], b.AT[k] ) ).ToArray();
						if ( ins.Idx > 3 ) return Const( 0, 'i' );
						return Mk( "tex", TexKinds.GetValueOrDefault( b.DxOp, "tex" + b.DxOp ), ins.Idx, 0, h.Lower, 'f', args );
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
				default:
					UsedMemory = true;
					return Mk( "leaf", "?" + ins.Op, 0, ins.Id, 0, TyChar( ins.Ty ) );
			}
		}
	}

	// ======================================================================================================== evaluation (interpreter + DAG)

	sealed class Env
	{
		public int Seed;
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

	sealed class RunResult
	{
		public Dictionary<int, double[]> Vals = new();
		public Dictionary<int, string> Taken = new();
		public Dictionary<(int Row, int Comp), double> Outputs = new();
		public string Aborted = "";
	}

	static RunResult Interpret( Fn f, Env env, Tracer tr )
	{
		var rr = new RunResult();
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
			var phiVals = new List<(Ins, double)>();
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

	static int HandleOf( Fn f, string tok )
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

	sealed class DagEval
	{
		readonly Env env; readonly RunResult rr; readonly Dictionary<N, double> memo = new();
		public DagEval( Env e, RunResult r ) { env = e; rr = r; }
		public double Eval( N n )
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

	// ======================================================================================================== printing

	sealed class Namer
	{
		public Dictionary<int, string> RowNames = new();   // cb4 row -> constant parameter name
		public Dictionary<int, string> TexNames = new();   // texture register -> parameter name
		public Dictionary<int, int> RowComps = new();      // row -> bitmask of components read anywhere
		public int MaterialCb = 4;

		public string Leaf( N n )
		{
			switch ( n.K )
			{
				case "cb":
				{
					var comp = "xyzw"[(int)n.V];
					if ( n.Cls == MaterialCb && RowNames.TryGetValue( n.R, out var nm ) )
						return RowComps.GetValueOrDefault( n.R ) == 1 ? nm : nm + "." + comp;
					return $"global(cb{n.Cls}[{n.R}].{comp})";
				}
				case "in": return $"in.{n.S}.{"xyzw"[(int)n.V]}";
				case "leaf": return n.S == "loop" ? $"loop#{n.R}" : $"{n.S}#{n.R}";
			}
			return "?";
		}

		public string Tex( N n )
		{
			var tn = TexNames.TryGetValue( n.Cls, out var s ) ? s : $"global_tex(t{n.Cls})";
			string comp = "rgba"[(int)n.V].ToString();
			var k = n.S switch { "sampleCmp" => "cmp", "load" => "load", "sampleLevel" => "lod", "sampleBias" => "bias", "sampleGrad" => "grad", _ => "" };
			return tn + ( k.Length > 0 ? "[" + k + "]" : "" ) + "." + comp;
		}
	}

	static string Num( double v )
	{
		var f = (float)v;
		if ( float.IsInfinity( f ) ) return f > 0 ? "inf" : "-inf";
		if ( float.IsNaN( f ) ) return "nan";
		return f.ToString( "0.#######", Inv );
	}

	sealed class Printer
	{
		readonly Namer nm;
		readonly Dictionary<N, string> names = new();
		public List<(string Name, N Node)> Defs = new();
		HashSet<N> named = new();
		readonly Dictionary<N, int> inl = new();
		readonly int limit;
		N? defining;

		public Printer( Namer n, int limit ) { nm = n; this.limit = limit; }

		static IEnumerable<N> Kids( N n ) => n.K == "tex" || n.K == "op" || n.K == "phi" ? n.A : Enumerable.Empty<N>();

		public void Plan( IEnumerable<N> roots )
		{
			var order = new List<N>(); var seen = new HashSet<N>();
			void Visit( N n ) { if ( !seen.Add( n ) ) return; foreach ( var k in Kids( n ) ) Visit( k ); order.Add( n ); }
			foreach ( var r in roots ) Visit( r );
			var uses = new Dictionary<N, int>();
			foreach ( var n in order ) foreach ( var k in Kids( n ) ) uses[k] = uses.GetValueOrDefault( k ) + 1;
			var rootSet = roots.ToHashSet();
			foreach ( var n in order )
			{
				int size = 1;
				foreach ( var k in Kids( n ) ) size += named.Contains( k ) || k.K is "c" or "cb" or "in" or "leaf" ? 1 : inl[k];
				bool leafish = n.K is "c" or "cb" or "in" or "leaf";
				bool multi = uses.GetValueOrDefault( n ) > 1 && size > 4 && !leafish;
				if ( !leafish && ( multi || size > limit ) && !rootSet.Contains( n ) || n.K == "tex" && uses.GetValueOrDefault( n ) > 1 && n.A.Any( a => !( a.K is "c" or "in" ) ) ) { named.Add( n ); size = 1; }
				inl[n] = size;
			}
			int idx = 1;
			foreach ( var n in order ) if ( named.Contains( n ) ) { names[n] = "t" + idx++; Defs.Add( (names[n], n) ); }
		}

		static int Prec( N n ) => n.K != "op" ? 9 : n.S switch
		{
			"select" => 1,
			"olt" or "ogt" or "oge" or "ole" or "oeq" or "one" or "ult" or "ugt" or "uge" or "ule" or "ueq" or "une" or "i:eq" or "i:ne" or "i:slt" or "i:sle" or "i:sgt" or "i:sge" or "i:ult" or "i:ule" or "i:ugt" or "i:uge" => 2,
			"fadd" or "fsub" or "add" or "sub" => 3,
			"fmul" or "fdiv" or "mul" or "and" or "or" or "xor" or "shl" or "lshr" or "ashr" or "sdiv" or "udiv" => 4,
			"neg" => 5,
			_ => 9,
		};

		public string Define( string name ) { var n = Defs.First( d => d.Name == name ).Node; defining = n; var s = E( n, 0 ); defining = null; return s; }
		public string Root( N n ) { defining = n; var s = E( n, 0 ); defining = null; return s; }

		string E( N n, int ctx )
		{
			if ( n != defining && names.TryGetValue( n, out var nn ) ) return nn;
			var save = defining; defining = null; // children of the node being defined may be named
			string s;
			int p = Prec( n );
			switch ( n.K )
			{
				case "c": s = n.T == 'b' ? ( n.V != 0 ? "true" : "false" ) : Num( n.V ); if ( n.V < 0 ) p = 5; break;
				case "cb": case "in": case "leaf": s = nm.Leaf( n ); break;
				case "tex":
				{
					var coords = n.A.Length == 0 ? "" : "@(" + string.Join( ", ", n.A.Select( a => E( a, 0 ) ) ) + ")";
					s = nm.Tex( n ) + coords; break;
				}
				case "phi": s = "phi{" + string.Join( " | ", n.S.Split( ',' ).Select( ( b, i ) => b + ":" + E( n.A[i], 0 ) ) ) + "}"; break;
				default:
					if ( n.S == "select" ) s = $"{E( n.A[0], 2 )} ? {E( n.A[1], 1 )} : {E( n.A[2], 1 )}";
					else if ( n.S is "fadd" or "add" ) s = $"{E( n.A[0], 3 )} + {E( n.A[1], 3 )}";
					else if ( n.S is "fsub" or "sub" ) s = $"{E( n.A[0], 3 )} - {E( n.A[1], 4 )}";
					else if ( n.S is "fmul" or "mul" ) s = $"{E( n.A[0], 4 )} * {E( n.A[1], 4 )}";
					else if ( n.S is "fdiv" or "sdiv" or "udiv" ) s = $"{E( n.A[0], 4 )} / {E( n.A[1], 5 )}";
					else if ( n.S == "neg" ) s = "-" + E( n.A[0], 5 );
					else if ( n.S is "and" or "or" or "xor" or "shl" or "lshr" or "ashr" ) s = $"{E( n.A[0], 4 )} {n.S} {E( n.A[1], 5 )}";
					else if ( Prec( n ) == 2 ) { var sym = n.S.Replace( "i:", "" ) switch { "olt" or "ult" or "slt" => "<", "ogt" or "ugt" or "sgt" => ">", "oge" or "uge" or "sge" => ">=", "ole" or "ule" or "sle" => "<=", "oeq" or "ueq" or "eq" => "==", _ => "!=" }; s = $"{E( n.A[0], 3 )} {sym} {E( n.A[1], 3 )}"; }
					else s = n.S + "(" + string.Join( ", ", n.A.Select( a => E( a, 0 ) ) ) + ")";
					break;
			}
			defining = save;
			return p < ctx ? "(" + s + ")" : s;
		}
	}

	// ======================================================================================================== graph / shader lookup

	sealed class GraphInfo { public string Path = ""; public string Mode = ""; public HashSet<string> TexParams = new( StringComparer.Ordinal ); }

	static readonly string[] TextureParamTypes = { "CMaterialParameterTexture", "CMaterialParameterCube", "CMaterialParameterTextureArray" };

	static GraphInfo ReadGraph( BundleIndex index, string path )
	{
		var gi = new GraphInfo { Path = path };
		try
		{
			var file = Cr2wFile.Parse( index.Read( path.Replace( '\\', '/' ) ) );
			foreach ( var c in file.Chunks )
			{
				if ( c.TypeName == "CMaterialGraph" ) { var tree = Cr2wReader.ReadChunk( file, c, out _ ); if ( tree.Get( "blendMode" ) is Cr2wScalar { Text: { } m } ) gi.Mode = m; }
				else if ( TextureParamTypes.Contains( c.TypeName ) )
				{
					var p = Cr2wReader.ReadChunk( file, c, out _ );
					if ( p.Get( "parameterName" ) is Cr2wScalar { Text: { } name } ) gi.TexParams.Add( name );
				}
			}
		}
		catch { }
		return gi;
	}

	static ShaderMetaProbe.Rec? PickRecord( List<ShaderMetaProbe.Rec> recs, uint? tag, out string why )
	{
		why = "";
		var withPs = recs.Where( r => r.Keys[1] != 0 ).ToList();
		if ( tag is { } tg ) { var x = withPs.Where( r => r.Tag == tg ).OrderBy( r => r.Offset ).FirstOrDefault(); why = $"tag 0x{tg:X} requested"; return x; }
		var fwd = withPs.Where( r => ( r.Tag & 0xF ) == 1 ).OrderBy( r => BitOperations.PopCount( r.Tag & ~0xFu ) ).ThenBy( r => r.Tag ).ToList();
		if ( fwd.Count == 0 ) { why = "no tag with low nibble 1; tags: " + string.Join( ",", recs.Select( r => "0x" + r.Tag.ToString( "X" ) ) ); return null; }
		var pick = fwd[0];
		why = $"forward main tag 0x{pick.Tag:X} (fewest flag bits of {fwd.Count} candidates: {string.Join( ",", fwd.Take( 8 ).Select( r => "0x" + r.Tag.ToString( "X" ) ) )}); distinct forward PS keys: {fwd.Select( r => r.Keys[1] ).Distinct().Count()}";
		return pick;
	}

	static string Hex( ulong v ) => Convert.ToHexString( BitConverter.GetBytes( v ) ).ToLowerInvariant();

	static string DisassemblePs( ShaderMetaProbe.Cache c, ulong key )
	{
		var dir = Path.Combine( Scratch, "alpha_cache" );
		Directory.CreateDirectory( dir );
		var ll = Path.Combine( dir, Hex( key ) + ".ll" );
		if ( File.Exists( ll ) && new FileInfo( ll ).Length > 100 ) return File.ReadAllText( ll );
		byte[]? blob;
		using ( var fs = File.OpenRead( CachePath ) ) blob = c.Entries.TryGetValue( key, out var e ) ? ShaderMetaProbe.ReadBlob( fs, e ) : null;
		if ( blob is null ) throw new InvalidDataException( "shader " + Hex( key ) + " missing or a stub" );
		var dxbc = Path.Combine( dir, Hex( key ) + ".dxbc" );
		File.WriteAllBytes( dxbc, blob );
		var psi = new ProcessStartInfo( Dxc, $"-dumpbin \"{dxbc}\"" ) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
		using var p = Process.Start( psi )!;
		var errTask = p.StandardError.ReadToEndAsync();
		var text = p.StandardOutput.ReadToEnd();
		p.WaitForExit();
		if ( text.Length < 100 ) throw new InvalidDataException( "dxc failed: " + errTask.Result );
		File.WriteAllText( ll, text );
		File.Delete( dxbc );
		return text;
	}

	// ======================================================================================================== analysis

	sealed class OutInfo { public string Name = ""; public N[] W = new N[4]; public bool[] Has = new bool[4]; public int MultiStores; public int Row; }

	sealed class Analysis
	{
		public string Graph = "", Why = "", Mode = "";
		public uint Tag; public ulong PsKey;
		public Fn Fn = null!; public Tracer Tr = null!; public Namer Nm = null!;
		public List<OutInfo> Outs = new();
		public string Error = "";
		public OutInfo? Primary;
		public List<(string Name, byte Slot)> List2 = new();
	}

	static Analysis Analyze( ShaderMetaProbe.Cache c, List<ShaderMetaProbe.Rec> recs, GraphInfo gi, uint? tag )
	{
		var a = new Analysis { Graph = gi.Path, Mode = gi.Mode };
		var rec = PickRecord( recs, tag, out a.Why );
		if ( rec is null ) { a.Error = "no forward record (" + a.Why + ")"; return a; }
		a.Tag = rec.Tag; a.PsKey = rec.Keys[1]; a.List2 = rec.List2;
		string text;
		try { text = DisassemblePs( c, rec.Keys[1] ); } catch ( Exception ex ) { a.Error = ex.Message; return a; }
		a.Fn = ParseIr( text );
		a.Tr = new Tracer( a.Fn );
		var nm = new Namer();
		foreach ( var (name, slot) in rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
		foreach ( var ins in a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
		{
			var h = HandleOf( a.Fn, ins.A[1] );
			if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
			foreach ( var ev in a.Fn.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
		}
		a.Nm = nm;
		// outputs
		var stores = a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).ToList();
		foreach ( var g in stores.GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( g => g.Key ) )
		{
			var o = new OutInfo { Row = g.Key, Name = g.Key < a.Fn.Out.Count ? $"{a.Fn.Out[g.Key].Name}{a.Fn.Out[g.Key].Index}" : "out" + g.Key };
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) )
			{
				var last = cg.Last();
				o.MultiStores += cg.Count() - 1;
				o.W[cg.Key] = a.Tr.Opnd( last.A[4], last.AT[4] ); o.Has[cg.Key] = true;
			}
			a.Outs.Add( o );
		}
		a.Primary = a.Outs.FirstOrDefault( o => o.Has[3] && o.W[3].K != "c" && o.Name.StartsWith( "SV_Target" ) ) ?? a.Outs.FirstOrDefault( o => o.Name.StartsWith( "SV_Target" ) );
		return a;
	}

	static IEnumerable<N> Walk( IEnumerable<N> roots )
	{
		var seen = new HashSet<N>(); var st = new Stack<N>( roots );
		while ( st.Count > 0 ) { var n = st.Pop(); if ( !seen.Add( n ) ) continue; yield return n; foreach ( var k in n.A ) st.Push( k ); }
	}

	// Leaf identity strings used to compare the expression with plain graph reachability on the IR
	static string LeafKey( N n ) => n.K switch
	{
		"cb" => $"cb{n.Cls}[{n.R}]",
		"in" => $"in{n.R}",
		"tex" => $"t{n.Cls}",
		_ => "",
	};

	static HashSet<string> IrReach( Fn f, int rootId )
	{
		var res = new HashSet<string>(); var seen = new HashSet<int>(); var st = new Stack<int>(); st.Push( rootId );
		while ( st.Count > 0 )
		{
			var id = st.Pop();
			if ( !seen.Add( id ) || !f.ById.TryGetValue( id, out var ins ) ) continue;
			if ( ins.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) { res.Add( $"cb{HandleOf( f, ins.A[1] )}[{( int.TryParse( ins.A[2], out var r ) ? r : -1 )}]" ); continue; }
			if ( ins.Callee.StartsWith( "dx.op.loadInput" ) ) { res.Add( "in" + ins.A[1] ); continue; }
			if ( Tracer.IsTexCall( ins ) ) { res.Add( "t" + HandleOf( f, ins.A[1] ) ); foreach ( var k in Tracer.TexArgs( ins ) ) if ( IsRef( ins.A[k], out var x ) ) st.Push( x ); continue; }
			if ( ins.Callee.StartsWith( "dx.op.rawBufferLoad" ) || ins.Callee.StartsWith( "dx.op.bufferLoad" ) ) { res.Add( "t" + HandleOf( f, ins.A[1] ) + "(buf)" ); continue; }
			if ( ins.Callee.Contains( "Handle" ) ) continue;
			foreach ( var t in ins.A ) if ( IsRef( t, out var x ) ) st.Push( x );
			foreach ( var p in ins.Phi ) if ( IsRef( p.V, out var x ) ) st.Push( x );
			if ( ins.Op == "phi" )
				foreach ( var (bk, lst) in f.Blocks )
				{
					if ( !f.Succ.TryGetValue( bk, out var sc2 ) || sc2.Count != 2 ) continue;
					var seenB = new HashSet<string>(); var stB = new Stack<string>(); stB.Push( bk );
					while ( stB.Count > 0 ) { var q = stB.Pop(); if ( !seenB.Add( q ) ) continue; if ( f.Succ.TryGetValue( q, out var nx ) ) foreach ( var y in nx ) stB.Push( y ); }
					if ( !seenB.Contains( ins.Blk ) ) continue;
					var mm = Regex.Match( lst[^1].Raw, @"^br i1 (%\d+)," );
					if ( mm.Success && IsRef( mm.Groups[1].Value, out var cx ) ) st.Push( cx );
				}
		}
		return res;
	}

	static string Describe( N n, Namer nm ) => n.K switch { "cb" => nm.Leaf( n ), "tex" => nm.Tex( n ).Split( '[', '.' )[0], "in" => nm.Leaf( n ).Replace( "in.", "" ).Split( '.' )[0], _ => "" };

	// One-line (or multi-line with definitions) rendering of a set of root nodes
	static string Render( Namer nm, N root, int limit, bool oneLine, out List<(string, string)> defs )
	{
		var pr = new Printer( nm, limit );
		pr.Plan( new[] { root } );
		defs = pr.Defs.Select( d => ( d.Name, pr.Define( d.Name ) ) ).ToList();
		return pr.Root( root );
	}

	static string Summary( Analysis a, IEnumerable<N> roots )
	{
		var leaves = Walk( roots ).Where( n => n.K is "cb" or "tex" or "in" or "leaf" ).ToList();
		var pars = leaves.Where( n => n.K == "cb" && n.Cls == a.Nm.MaterialCb ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var tex = leaves.Where( n => n.K == "tex" ).Select( n => a.Nm.Tex( n ).Split( '.' )[0] ).Distinct().OrderBy( x => x ).ToList();
		var glob = leaves.Where( n => n.K == "cb" && n.Cls != a.Nm.MaterialCb ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var inp = leaves.Where( n => n.K == "in" ).Select( n => a.Nm.Leaf( n ) ).Distinct().OrderBy( x => x ).ToList();
		var lp = leaves.Where( n => n.K == "leaf" ).Select( n => a.Nm.Leaf( n ) ).Distinct().ToList();
		return $"params[{string.Join( ",", pars )}] tex[{string.Join( ",", tex )}] globals[{string.Join( ",", glob )}] inputs[{string.Join( ",", inp )}]" + ( lp.Count > 0 ? $" other[{string.Join( ",", lp )}]" : "" );
	}

	static string Describe( Analysis a, OutInfo o, int comp, int limit, bool oneLine )
	{
		var n = o.W[comp];
		var s = Render( a.Nm, n, limit, oneLine, out var defs );
		if ( defs.Count == 0 ) return s;
		return s + ( oneLine ? "   where " + string.Join( "; ", defs.Select( d => d.Item1 + " = " + d.Item2 ) ) : "\n" + string.Join( "\n", defs.Select( d => "      " + d.Item1 + " = " + d.Item2 ) ) );
	}

	static string Colour( Analysis a, OutInfo o, int limit, bool oneLine )
	{
		if ( !( o.Has[0] && o.Has[1] && o.Has[2] ) ) return "(rgb not written)";
		var roots = new[] { o.W[0], o.W[1], o.W[2] };
		long sz = Walk( roots ).Count();
		if ( roots[0] == roots[1] && roots[1] == roots[2] ) { var s = Describe( a, o, 0, limit, oneLine ); return "grey: " + ( sz > 400 ? "("+ sz + " distinct nodes) " + Summary( a, roots ) : s ); }
		if ( sz > 600 ) return $"(large: {sz} distinct nodes) " + Summary( a, roots );
		return string.Join( oneLine ? " ; " : "\n", Enumerable.Range( 0, 3 ).Select( k => "rgb"[k] + " = " + Describe( a, o, k, limit, oneLine ) ) );
	}

	// ======================================================================================================== commands

	static ShaderMetaProbe.Cache LoadCache()
	{
		var c = ShaderMetaProbe.Load();
		ShaderMetaProbe.Parse( c );
		if ( c.Stop != "" ) throw new InvalidDataException( "meta parse stopped: " + c.Stop );
		return c;
	}

	static int WithStack( Func<int> f )
	{
		int rc = 1; Exception? ex = null;
		var th = new Thread( () => { try { rc = f(); } catch ( Exception e ) { ex = e; } }, 768 * 1024 * 1024 );
		th.Start(); th.Join();
		if ( ex is not null ) { Console.WriteLine( "FAILED: " + ex ); return 1; }
		return rc;
	}

	// Tw3.Tool shader-alpha <graph path substring> [tagHex]
	public static int Run( string sub, string? tagHex ) => WithStack( () =>
	{
		var c = LoadCache();
		var graphs = c.Recs.Where( r => r.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).ToList();
		if ( graphs.Count == 0 ) { Console.WriteLine( "no graph matches " + sub ); return 1; }
		var g = graphs.FirstOrDefault( x => x.Key.Equals( sub, StringComparison.OrdinalIgnoreCase ) ) ?? graphs[0];
		if ( graphs.Count > 1 ) Console.WriteLine( $"{graphs.Count} graphs match; using {g.Key}. Others: {string.Join( ", ", graphs.Skip( 1 ).Take( 6 ).Select( x => x.Key ) )}" );
		using var index = BundleIndex.Open( Bundles );
		var gi = ReadGraph( index, g.Key );
		var a = Analyze( c, g.ToList(), gi, tagHex is null ? null : Convert.ToUInt32( tagHex, 16 ) );
		Print( a, false );
		return a.Error == "" ? 0 : 1;
	} );

	static void Print( Analysis a, bool oneLine )
	{
		Console.WriteLine( $"graph {a.Graph}  blendMode {a.Mode}" );
		Console.WriteLine( $"  selection: {a.Why}" );
		if ( a.Error != "" ) { Console.WriteLine( "  ERROR " + a.Error ); return; }
		Console.WriteLine( $"  tag 0x{a.Tag:X} pixel shader {Hex( a.PsKey )}; targets: {string.Join( ", ", a.Outs.Select( o => o.Name + "(" + string.Concat( Enumerable.Range( 0, 4 ).Where( k => o.Has[k] ).Select( k => "xyzw"[k] ) ) + ")" ) )}" );
		Console.WriteLine( "  pixel parameters: " + string.Join( ", ", a.List2.Select( l => a.Nm.TexNames.GetValueOrDefault( l.Slot ) == l.Name ? "tex t" + l.Slot + " " + l.Name : "cb4[" + l.Slot + "] " + l.Name ) ) );
		foreach ( var o in a.Outs )
		{
			Console.WriteLine( $"  {o.Name}{( o == a.Primary ? "   <- primary alpha target" : "" )}" );
			for ( int k = 3; k >= 0; k-- ) if ( o.Has[k] && ( k == 3 || o == a.Primary ) )
				{
					if ( k < 3 ) { Console.WriteLine( "    colour: " + Colour( a, o, 60, false ).Replace( "\n", "\n    " ) ); break; }
					Console.WriteLine( $"    alpha = {Describe( a, o, 3, 60, false )}" );
					if ( o.MultiStores > 0 ) Console.WriteLine( $"    note: {o.MultiStores} repeated stores to this target, the last one in program order is shown" );
					if ( o.W[3].K != "c" ) Console.WriteLine( "    deps: " + Summary( a, new[] { o.W[3] } ) );
					if ( o != a.Primary ) break;
				}
		}
		if ( a.Tr.UsedMemory ) Console.WriteLine( "  note: shader uses instructions the tracer treats as opaque leaves (memory/other)" );
	}

	// mesh counts per blended graph (cached in the scratchpad)
	static Dictionary<string, (int Meshes, string Mode)> GraphMeshCounts( BundleIndex index, Dictionary<string, GraphInfo> graphs )
	{
		var cache = Path.Combine( Scratch, "alpha_mesh_counts.txt" );
		var res = new Dictionary<string, (int, string)>( StringComparer.OrdinalIgnoreCase );
		if ( File.Exists( cache ) )
		{
			foreach ( var l in File.ReadAllLines( cache ) ) { var p = l.Split( '\t' ); res[p[0]] = (int.Parse( p[1] ), p[2]); }
			return res;
		}
		var counts = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			foreach ( var gp in file.Imports.Select( i => BundleIndex.NormalizePath( i.Path ) ).Where( p => graphs.ContainsKey( p ) ).Distinct() ) counts[gp] = counts.GetValueOrDefault( gp ) + 1;
		}
		File.WriteAllLines( cache, counts.Select( kv => $"{kv.Key}\t{kv.Value}\t{graphs[kv.Key].Mode}" ) );
		foreach ( var kv in counts ) res[kv.Key] = (kv.Value, graphs[kv.Key].Mode);
		return res;
	}

	static Dictionary<string, GraphInfo> BlendedGraphs( BundleIndex index )
	{
		var cache = new Dictionary<string, GraphInfo>( StringComparer.OrdinalIgnoreCase );
		foreach ( var path in index.Files.Keys.Where( k => k.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var gi = ReadGraph( index, path );
			if ( gi.Mode == "RBM_AlphaBlend" || gi.Mode == "RBM_Addtive" ) cache[path] = gi;
		}
		return cache;
	}

	static string OneLine( string s, int max ) { s = s.Replace( "\r", "" ).Replace( "\n", " " ); return s.Length > max ? s[..max] + " ...[+" + ( s.Length - max ) + " chars]" : s; }

	// Tw3.Tool shader-alpha-sweep: all blended graphs used by at least one mesh; report in the scratchpad
	public static int Sweep() => WithStack( () =>
	{
		var sw = Stopwatch.StartNew();
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		var graphs = BlendedGraphs( index );
		Console.WriteLine( $"{graphs.Count} blended graphs ({graphs.Values.Count( g => g.Mode == "RBM_AlphaBlend" )} alpha, {graphs.Values.Count( g => g.Mode == "RBM_Addtive" )} additive); {sw.Elapsed.TotalSeconds:F0}s" );
		var counts = GraphMeshCounts( index, graphs );
		Console.WriteLine( $"{counts.Count} of them are imported by at least one mesh; {sw.Elapsed.TotalSeconds:F0}s" );
		var byPath = c.Recs.GroupBy( r => BundleIndex.NormalizePath( r.Path ).ToLowerInvariant() ).ToDictionary( g => g.Key, g => g.ToList() );
		var lines = new List<(int Meshes, string Line)>();
		var detail = new StringBuilder();
		int ok = 0, fail = 0;
		foreach ( var (path, (meshes, mode)) in counts.OrderByDescending( kv => kv.Value.Meshes ) )
		{
			var key = path.ToLowerInvariant();
			string line;
			if ( !byPath.TryGetValue( key, out var recs ) ) { lines.Add( (meshes, $"{path}\t{meshes}\t{mode}\tNO SHADER RECORDS" ) ); fail++; continue; }
			try
			{
				var a = Analyze( c, recs, graphs[path], null );
				{ var old = Console.Out; var w2 = new StringWriter(); Console.SetOut( w2 ); try { Print( a, false ); } finally { Console.SetOut( old ); } detail.AppendLine( $"=== {meshes} meshes ===" ); detail.Append( w2 ); }
				if ( a.Error != "" || a.Primary is null ) { line = $"{path}\t{meshes}\t{mode}\tERROR {a.Error}"; fail++; }
				else
				{
					var o = a.Primary;
					string alpha = o.Has[3] ? OneLine( Describe( a, o, 3, 40, true ), 700 ) : "(no alpha written)";
					string col = OneLine( Colour( a, o, 40, true ), 1500 );
					string others = string.Join( " | ", a.Outs.Where( x => x != o ).Select( x => x.Name + ".w=" + ( x.Has[3] ? OneLine( Describe( a, x, 3, 40, true ), 160 ) : "-" ) ) );
					var deps = o.Has[3] ? Summary( a, new[] { o.W[3] } ) : "";
					line = $"{path}\t{meshes}\t{mode}\ttag 0x{a.Tag:X}\t{o.Name}.w = {alpha}\tcolour: {col}\talphaDeps: {deps}" + ( others.Length > 0 ? $"\tother targets: {others}" : "" );
					ok++;
				}
			}
			catch ( Exception ex ) { line = $"{path}\t{meshes}\t{mode}\tEXCEPTION {ex.GetType().Name}: {ex.Message}"; fail++; }
			lines.Add( (meshes, line) );
		}
		var outPath = Path.Combine( Scratch, "alpha_sweep.txt" );
		File.WriteAllLines( outPath, new[] { "graph\tmeshes\tmode\ttag\talpha expression\tcolour term\talpha deps\t[other targets]" }.Concat( lines.OrderByDescending( l => l.Meshes ).Select( l => l.Line ) ) );
		File.WriteAllText( Path.Combine( Scratch, "alpha_sweep_full.txt" ), detail.ToString() );
		Console.WriteLine( $"{ok} analysed, {fail} failed; report: {outPath}; {sw.Elapsed.TotalSeconds:F0}s" );
		return 0;
	} );

	// Tw3.Tool shader-alpha-verify <graph substring>...: interpreter vs simplified expression on 6 pseudo-random inputs, plus dependency cross-check
	public static int Verify( string[] subs ) => WithStack( () =>
	{
		var c = LoadCache();
		using var index = BundleIndex.Open( Bundles );
		int bad = 0;
		foreach ( var sub in subs )
		{
			var g = c.Recs.Where( r => r.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).GroupBy( r => r.Path ).FirstOrDefault();
			if ( g is null ) { Console.WriteLine( sub + ": no graph" ); bad++; continue; }
			var a = Analyze( c, g.ToList(), ReadGraph( index, g.Key ), null );
			if ( a.Error != "" || a.Primary is null ) { Console.WriteLine( $"{g.Key}: {a.Error}" ); bad++; continue; }
			Console.WriteLine( $"{g.Key}: tag 0x{a.Tag:X} ps {Hex( a.PsKey )} {a.Fn.All.Count} instructions, {a.Fn.Blocks.Count} blocks, {a.Fn.All.Count( i => i.Op == "phi" )} phis" );
			{
				// every traced SSA value (not only the outputs): DAG value vs the interpreter's value of that instruction
				double worstAll = 0; long compared = 0, bigNodes = 0; int runsOk = 0;
				for ( int seed = 11; seed <= 16; seed++ )
				{
					var env = new Env { Seed = seed };
					var rr = Interpret( a.Fn, env, a.Tr );
					if ( rr.Aborted != "" ) continue;
					runsOk++;
					var ev = new DagEval( env, rr );
					foreach ( var (ssa, node) in a.Tr.Memo.ToList() )
					{
						if ( node.K == "leaf" || !rr.Vals.TryGetValue( ssa, out var tv ) || tv.Length != 1 ) continue;
						var got = ev.Eval( node ); var truth = tv[0];
						if ( double.IsNaN( truth ) || double.IsNaN( got ) || double.IsInfinity( truth ) || double.IsInfinity( got ) ) continue;
						compared++; if ( Math.Abs( truth ) > 1e-3 ) bigNodes++;
						worstAll = Math.Max( worstAll, Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) ) );
					}
				}
				Console.WriteLine( $"  all traced values: {compared} comparisons over {runsOk} interpreter runs ({bigNodes} with |value| > 1e-3), max rel err {worstAll:E2}" );
				if ( worstAll > 1e-3 ) bad++;
			}
			foreach ( var o in a.Outs )
				for ( int k = 0; k < 4; k++ )
				{
					if ( !o.Has[k] ) continue;
					double worst = 0; int runs = 0, skipped = 0; string note = ""; int nans = 0; string vals = "";
					for ( int seed = 1; seed <= 6; seed++ )
					{
						var env = new Env { Seed = seed };
						var rr = Interpret( a.Fn, env, a.Tr );
						if ( rr.Aborted != "" ) { skipped++; note = rr.Aborted; continue; }
						// the interpreter's stored output for (row, comp)
						int row = o.Row;
						double truth = rr.Outputs[( row, k )];
						double got = new DagEval( env, rr ).Eval( o.W[k] );
						double err = double.IsNaN( truth ) && double.IsNaN( got ) || truth == got ? 0 : Math.Abs( truth - got ) / ( 1e-3 + Math.Abs( truth ) );
						if ( double.IsNaN( err ) ) err = 1e9;
						worst = Math.Max( worst, err ); runs++; if ( double.IsNaN( truth ) ) nans++; vals += ( vals.Length > 0 ? "," : "" ) + Num( truth );
					}
					string dep = "";
					if ( k == 3 && o.W[3].K != "c" )
					{
						var last = a.Fn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) && int.Parse( i.A[1] ) == o.Row && int.Parse( i.A[3] ) == 3 ).Last();
						IsRef( last.A[4], out var rid );
						var ir = IrReach( a.Fn, rid );
						var ex = Walk( new[] { o.W[3] } ).Select( LeafKey ).Where( s => s.Length > 0 ).ToHashSet();
						var loopLeaves = Walk( new[] { o.W[3] } ).Count( n => n.K == "leaf" );
						bool subset = ex.IsSubsetOf( ir );
						dep = $" deps: expr {ex.Count} leaves, reachability {ir.Count}, expr subset of reach {subset}, reach-not-in-expr [{string.Join( ",", ir.Except( ex ).OrderBy( x => x ) )}] expr-not-in-reach [{string.Join( ",", ex.Except( ir ).OrderBy( x => x ) )}]" + ( loopLeaves > 0 ? $" ({loopLeaves} opaque leaves)" : "" );
						if ( !subset ) bad++;
					}
					Console.WriteLine( $"  {o.Name}.{"xyzw"[k]}: {runs} runs max rel err {worst:E2} (NaN results {nans}; interpreter values {vals}){( skipped > 0 ? $" ({skipped} interpreter runs aborted: {note})" : "" )}{dep}" );
					if ( worst > 1e-3 ) bad++;
				}
		}
		Console.WriteLine( bad == 0 ? "VERIFY OK" : $"VERIFY: {bad} problem(s)" );
		return bad == 0 ? 0 : 1;
	} );
}
