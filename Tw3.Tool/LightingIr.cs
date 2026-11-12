using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

// Small, self-contained reader and interpreter for the LLVM-IR text that `dxc -dumpbin` prints for the DXIL shaders of the game's
// static shader cache (the lighting / post-process passes). It does not share code with the material-graph tracer in ShaderAlphaProbe.cs.
//   Tw3.Tool light-ir <ll file or 32-hex key> [outFile]   - readable listing (constants decoded, extractvalue folded, resources named)
// The interpreter (LightingIr.Run) evaluates one invocation with resources answered by a LightingIr.Env.
static class LightingIr
{
	/// <summary>Directory of the .ll files written by `shader-static-scan <dir>`; override with TW3_STATIC_LL.</summary>
	public static string StaticDir => Environment.GetEnvironmentVariable( "TW3_STATIC_LL" ) ?? Path.Combine( Path.GetTempPath(), "tw3_static_ll" );

	public sealed class Ins
	{
		public int Id = -1; public string Op = ""; public string Ty = ""; public string Callee = ""; public string Pred = "";
		public string[] A = Array.Empty<string>(); public string[] AT = Array.Empty<string>();
		public string Comment = ""; public string Raw = ""; public int Block; public int Idx; public int Comp;
		public int[] PhiFrom = Array.Empty<int>(); public int[] Targets = Array.Empty<int>();
	}

	public sealed class Fn
	{
		public List<Ins> All = new();
		public Dictionary<int, Ins> ById = new();
		public Dictionary<int, int> BlockStart = new(); // block id -> index in All
		public string Name = "";
	}

	static readonly Regex DefRe = new( @"^\s*(%(\d+) = )?(.*)$", RegexOptions.Compiled );

	static List<string> SplitTop( string s )
	{
		var res = new List<string>(); int depth = 0, start = 0;
		for ( int i = 0; i < s.Length; i++ )
		{
			char c = s[i];
			if ( c == '(' || c == '{' || c == '[' ) depth++;
			else if ( c == ')' || c == '}' || c == ']' ) depth--;
			else if ( c == ',' && depth == 0 ) { res.Add( s[start..i].Trim() ); start = i + 1; }
		}
		if ( start < s.Length ) res.Add( s[start..].Trim() );
		return res;
	}

	static string LastTok( string s ) { s = s.Trim(); int i = s.LastIndexOf( ' ' ); return i < 0 ? s : s[( i + 1 )..]; }
	static string TypeOf( string s ) { s = s.Trim(); int i = s.LastIndexOf( ' ' ); return i < 0 ? "" : s[..i].Trim(); }

	public static Fn Parse( string text )
	{
		var f = new Fn();
		var lines = text.Split( '\n' );
		int i = 0;
		while ( i < lines.Length && !lines[i].StartsWith( "define " ) ) i++;
		if ( i >= lines.Length ) throw new InvalidDataException( "no define" );
		f.Name = Regex.Match( lines[i], @"@(\w+)" ).Groups[1].Value;
		int block = 0;
		for ( i++; i < lines.Length; i++ )
		{
			var line = lines[i].TrimEnd( '\r' );
			if ( line.StartsWith( "}" ) ) break;
			var lm = Regex.Match( line, @"^; <label>:(\d+)" );
			if ( lm.Success ) { block = int.Parse( lm.Groups[1].Value ); f.BlockStart[block] = f.All.Count; continue; }
			if ( line.Length == 0 || line.StartsWith( ";" ) || !line.StartsWith( "  " ) ) continue;
			string comment = ""; int sc = line.IndexOf( "  ; ", StringComparison.Ordinal );
			string code = line;
			if ( sc >= 0 ) { comment = line[( sc + 4 )..]; code = line[..sc]; }
			var m = DefRe.Match( code ); int id = m.Groups[2].Success ? int.Parse( m.Groups[2].Value ) : -1;
			var body = m.Groups[3].Value.Trim();
			var ins = new Ins { Id = id, Raw = body, Comment = comment, Block = block, Idx = f.All.Count };
			if ( f.All.Count == 0 ) f.BlockStart[0] = 0;
			ParseBody( ins, body );
			f.All.Add( ins ); if ( id >= 0 ) f.ById[id] = ins;
		}
		return f;
	}

	static readonly HashSet<string> Flags = new() { "fast", "nsw", "nuw", "exact", "inbounds", "nnan", "ninf", "nsz", "arcp", "contract", "afn", "reassoc" };

	static void ParseBody( Ins n, string body )
	{
		var toks = body.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).ToList();
		n.Op = toks[0];
		if ( n.Op == "call" )
		{
			var m = Regex.Match( body, @"call\s+(.+?)\s+@([\w.]+)\((.*)\)\s*$" );
			n.Ty = m.Groups[1].Value; n.Callee = m.Groups[2].Value;
			var args = SplitTop( m.Groups[3].Value );
			n.A = args.Select( LastTokArg ).ToArray(); n.AT = args.Select( TypeOfArg ).ToArray();
			return;
		}
		if ( n.Op == "br" )
		{
			var ids = Regex.Matches( body, @"label %(\d+)" ).Select( x => int.Parse( x.Groups[1].Value ) ).ToArray();
			n.Targets = ids;
			if ( ids.Length == 2 ) { n.A = new[] { Regex.Match( body, @"br i1 (\S+)," ).Groups[1].Value }; }
			return;
		}
		if ( n.Op == "ret" ) return;
		if ( n.Op == "atomicrmw" ) { var m = Regex.Match( body, @"atomicrmw (\w+) .*? (@""[^""]*""|%\d+), \w+ (\S+)" ); n.Pred = m.Groups[1].Value; n.A = new[] { m.Groups[2].Value.TrimEnd( (char)44 ), m.Groups[3].Value }; return; }
		if ( n.Op == "phi" )
		{
			n.Ty = toks[1];
			var ms = Regex.Matches( body, @"\[\s*([^,\]]+?),\s*%(\d+)\s*\]" );
			n.A = ms.Select( x => x.Groups[1].Value.Trim() ).ToArray();
			n.PhiFrom = ms.Select( x => int.Parse( x.Groups[2].Value ) ).ToArray();
			return;
		}
		if ( n.Op == "alloca" ) { n.Ty = Regex.Match( body, @"alloca (\[\d+ x \w+\])" ).Groups[1].Value; return; }
		if ( n.Op == "store" ) { var p = SplitTop( body[6..] ); n.Ty = TypeOf( p[0] ); n.A = new[] { LastTok( p[0] ), LastTok( p[1] ) }; return; }
		if ( n.Op == "load" ) { var p = SplitTop( body[5..] ); n.Ty = p[0].Trim(); n.A = new[] { LastTok( p[1] ) }; return; }
		if ( n.Op == "getelementptr" )
		{
			var p = SplitTop( body.Replace( "getelementptr inbounds ", "" ).Replace( "getelementptr ", "" ) );
			n.A = p.Skip( 1 ).Select( LastTok ).ToArray(); return;
		}
		if ( n.Op == "extractvalue" ) { var p = SplitTop( body[12..] ); n.A = new[] { LastTok( p[0] ) }; n.Comp = int.Parse( p[1] ); return; }
		if ( n.Op is "zext" or "sext" or "sitofp" or "uitofp" or "fptosi" or "fptoui" or "bitcast" or "trunc" or "fpext" or "fptrunc" )
		{
			var m = Regex.Match( body, @"^\w+ (\S+) (\S+) to (\S+)" );
			n.Ty = m.Groups[3].Value; n.AT = new[] { m.Groups[1].Value }; n.A = new[] { m.Groups[2].Value }; return;
		}
		// binary / compare / select
		int k = 1;
		if ( n.Op is "fcmp" or "icmp" ) { while ( Flags.Contains( toks[k] ) ) k++; n.Pred = toks[k]; k++; }
		while ( k < toks.Count && Flags.Contains( toks[k] ) ) k++;
		var rest = string.Join( " ", toks.Skip( k ) );
		var parts = SplitTop( rest );
		if ( n.Op == "select" ) { n.Ty = TypeOf( parts[1] ); n.A = parts.Select( LastTok ).ToArray(); return; }
		n.Ty = rest.Split( ' ' )[0];
		n.A = new[] { LastTok( parts[0] ), parts[1].Trim() };
	}

	static string LastTokArg( string s )
	{
		s = s.Trim();
		if ( s.StartsWith( "%dx.types.ResBind" ) ) return s.Contains( (char)123 ) ? s[s.IndexOf( (char)123 )..] : "{ i32 0, i32 0, i32 0, i8 0 }";
		return LastTok( s );
	}
	static string TypeOfArg( string s ) => s.TrimStart().StartsWith( "%dx.types.ResBind" ) ? "ResBind" : TypeOf( s );

	// ------------------------------------------------------------------------------------------------ listing

	static string Num( string tok )
	{
		if ( tok.StartsWith( "0x" ) ) { var d = BitConverter.Int64BitsToDouble( Convert.ToInt64( tok[2..], 16 ) ); return ( (float)d ).ToString( "R", CultureInfo.InvariantCulture ); }
		return tok;
	}

	public static string Listing( Fn f )
	{
		var sb = new StringBuilder();
		var handleName = new Dictionary<int, string>();
		foreach ( var n in f.All )
		{
			if ( f.BlockStart.TryGetValue( n.Idx, out var _ ) ) { }
		}
		var blockAt = f.BlockStart.GroupBy( kv => kv.Value ).ToDictionary( g => g.Key, g => g.Select( x => x.Key ).ToList() );
		string R( string a ) => a.StartsWith( "%" ) ? ( handleName.TryGetValue( int.Parse( a[1..] ), out var nm ) ? nm : a ) : Num( a );
		var folded = new Dictionary<int, string>();
		foreach ( var n in f.All )
		{
			if ( blockAt.TryGetValue( n.Idx, out var bl ) ) foreach ( var b in bl ) sb.Append( $"L{b}:\n" );
			string Rf( string a ) => a.StartsWith( "%" ) && folded.TryGetValue( int.Parse( a[1..] ), out var fv ) ? fv : R( a );
			string text;
			switch ( n.Op )
			{
				case "extractvalue": folded[n.Id] = $"{Rf( n.A[0] )}.{"xyzw"[Math.Min( n.Comp, 3 )]}"; if ( n.Comp > 3 ) folded[n.Id] = $"{Rf( n.A[0] )}.{n.Comp}"; continue;
				case "call":
					if ( n.Callee.StartsWith( "dx.op.createHandleFromBinding" ) )
					{
						var cls = new[] { "t", "u", "cb", "s" }[int.Parse( n.A[1][^2..^1] == "}" ? "0" : Regex.Match( n.A[1], @"i8 (\d)" ).Groups[1].Value )];
						var reg = n.A[2].StartsWith( "%" ) ? "?" + n.A[2] : n.A[2];
						handleName[n.Id] = cls + reg; continue;
					}
					if ( n.Callee.StartsWith( "dx.op.annotateHandle" ) ) { handleName[n.Id] = R( n.A[1] ); continue; }
					var cname = Regex.Match( n.Comment, @"^(\w+)" ).Groups[1].Value;
					if ( n.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) { folded[n.Id] = $"{R( n.A[1] )}[{Rf( n.A[2] )}]"; continue; }
					text = $"{cname}( {string.Join( ", ", n.A.Skip( 1 ).Select( Rf ) )} )";
					if ( n.Id < 0 ) text = $"{cname}( {string.Join( ", ", n.A.Skip( 1 ).Select( Rf ) )} )";
					break;
				case "br": text = n.Targets.Length == 1 ? $"br L{n.Targets[0]}" : $"br {Rf( n.A[0] )} ? L{n.Targets[0]} : L{n.Targets[1]}"; break;
				case "phi": text = "phi " + string.Join( " ", n.A.Zip( n.PhiFrom, ( a, b ) => $"[L{b}: {Rf( a )}]" ) ); break;
				case "store": text = $"store {Rf( n.A[1] )} <- {Rf( n.A[0] )}"; break;
				case "ret": text = "ret"; break;
				case "fcmp": case "icmp": text = $"{n.Op} {n.Pred} {Rf( n.A[0] )}, {Rf( n.A[1] )}"; break;
				case "select": text = $"select {Rf( n.A[0] )} ? {Rf( n.A[1] )} : {Rf( n.A[2] )}"; break;
				case "zext": case "sext": case "sitofp": case "uitofp": case "fptosi": case "fptoui": case "bitcast": case "trunc": text = $"{n.Op}.{n.Ty} {Rf( n.A[0] )}"; break;
				case "fadd": text = $"{Rf( n.A[0] )} + {Rf( n.A[1] )}"; break;
				case "fsub": text = $"{Rf( n.A[0] )} - {Rf( n.A[1] )}"; break;
				case "fmul": text = $"{Rf( n.A[0] )} * {Rf( n.A[1] )}"; break;
				case "fdiv": text = $"{Rf( n.A[0] )} / {Rf( n.A[1] )}"; break;
				default: text = $"{n.Op} {string.Join( ", ", n.A.Select( Rf ) )}"; break;
			}
			if ( n.Id >= 0 ) sb.Append( $"  %{n.Id} = {text}\n" ); else sb.Append( $"  {text}\n" );
		}
		return sb.ToString();
	}

	public static string LoadLl( string keyOrPath )
	{
		if ( File.Exists( keyOrPath ) ) return File.ReadAllText( keyOrPath );
		var m = Directory.GetFiles( StaticDir, keyOrPath + "*.ll" );
		if ( m.Length == 0 ) throw new FileNotFoundException( keyOrPath );
		return File.ReadAllText( m[0] );
	}

	public static int ListCommand( string keyOrPath, string? outFile )
	{
		var f = Parse( LoadLl( keyOrPath ) );
		var s = Listing( f );
		if ( outFile is null ) Console.Write( s ); else File.WriteAllText( outFile, s );
		Console.WriteLine( $"{f.Name}: {f.All.Count} instructions" );
		return 0;
	}

	// ------------------------------------------------------------------------------------------------ interpreter

	public abstract class Env
	{
		/// <summary>cbuffer register slot (HLSL cbN), 16-byte row, component 0..3; floats are returned as double, integer reads get the raw bits.</summary>
		public abstract double CBuf( int slot, int row, int comp, bool asInt );
		/// <summary>Texture or structured-buffer read: class 't', slot, operation name, integer or float coordinates, component 0..3.</summary>
		public abstract double Tex( int slot, string op, double[] coord, int comp, bool asInt );
		public virtual double Input( int element, int comp ) => 0;
		public virtual double ThreadId( int comp ) => 0;
		public virtual double GroupId( int comp ) => 0;
		public virtual double GroupThread( int comp ) => 0;
	}

	public sealed class RunResult
	{
		public Dictionary<(int row, int comp), double> Outputs = new();
		public Dictionary<(int slot, int x, int y, int comp), double> UavStores = new();
		public bool Discarded; public string Aborted = ""; public long Steps;
		public List<(string op, int slot, double[] coord)> Reads = new();
		public Dictionary<int, double> Values = new();
	}

	sealed class Val { public double D; public long L; public double[]? S; public string? P; }

	static float F( double d ) => (float)d;
	static long Wrap( long v, string ty ) => ty switch { "i1" => v & 1, "i8" => v & 0xFF, "i32" => (int)v, _ => v };

	public static RunResult Run( Fn f, Env env, int maxSteps = 2_000_000, int stopAtBlock = -1 )
	{
		var res = new RunResult();
		var vals = new Dictionary<int, Val>();
		var mem = new Dictionary<string, double[]>();
		double[] Mem( string name ) { if ( !mem.TryGetValue( name, out var m ) ) mem[name] = m = new double[1024]; return m; }
		Val Get( string a, string ty )
		{
			if ( a.StartsWith( "@" ) ) return new Val { P = a };
			if ( a.StartsWith( "%" ) ) return vals.TryGetValue( int.Parse( a[1..] ), out var v ) ? v : new Val();
			if ( ty is "float" or "double" or "half" )
			{
				if ( a.StartsWith( "0x" ) ) return new Val { D = BitConverter.Int64BitsToDouble( Convert.ToInt64( a[2..], 16 ) ) };
				if ( a == "undef" ) return new Val();
				return new Val { D = double.Parse( a, CultureInfo.InvariantCulture ) };
			}
			if ( a == "true" ) return new Val { L = 1 };
			if ( a == "false" || a == "undef" || a == "zeroinitializer" ) return new Val();
			return new Val { L = long.Parse( a, CultureInfo.InvariantCulture ) };
		}
		int block = 0, prev = -1, pc = 0;
		var handleOf = new Dictionary<int, (char cls, int reg)>();
		long steps = 0;
		while ( true )
		{
			if ( ++steps > maxSteps ) { res.Aborted = "step limit"; foreach ( var kv in vals ) res.Values[kv.Key] = kv.Value.D; break; }
			var n = f.All[pc]; if ( Environment.GetEnvironmentVariable( "TW3_IRTRACE" ) == "1" ) Console.Error.WriteLine( n.Raw );
			int next = pc + 1;
			switch ( n.Op )
			{
				case "br":
					{
						int tgt = n.Targets.Length == 1 || Get( n.A[0], "i1" ).L != 0 ? n.Targets[0] : n.Targets[1];
						prev = n.Block; block = tgt; next = f.BlockStart[tgt];
						// phi evaluation: all phis at the start of the target block read the values as of the branch
						var phis = new List<(int id, Val v)>();
						for ( int k = next; k < f.All.Count && f.All[k].Op == "phi"; k++ )
						{
							var p = f.All[k]; int ix = Array.IndexOf( p.PhiFrom, prev );
							if ( ix < 0 ) { res.Aborted = $"phi %{p.Id} has no edge from L{prev}"; return res; }
							var src = Get( p.A[ix], p.Ty ); phis.Add( (p.Id, new Val { D = src.D, L = src.L, S = src.S }) );
						}
						foreach ( var (id, v) in phis ) vals[id] = v;
						int skip = next; while ( skip < f.All.Count && f.All[skip].Op == "phi" ) skip++;
						next = skip;
						if ( tgt == stopAtBlock ) { foreach ( var kv in vals ) res.Values[kv.Key] = kv.Value.S is null ? kv.Value.D : double.NaN; res.Steps = steps; return res; }
						break;
					}
				case "ret": foreach ( var kv in vals ) res.Values[kv.Key] = kv.Value.S is null ? kv.Value.D : double.NaN; res.Steps = steps; return res;
				case "phi": break;
case "alloca": { vals[n.Id] = new Val { P = "a" + n.Id }; break; }				case "getelementptr": { var b = Get( n.A[0], "i32" ); int idx = (int)Get( n.A[^1], "i32" ).L; vals[n.Id] = new Val { P = b.P, L = b.L + idx }; break; }				case "store": { var p = Get( n.A[1], "i32" ); var v = Get( n.A[0], n.Ty ); Mem( p.P! )[p.L] = n.Ty == "float" ? v.D : v.L; break; }				case "load": { var p = Get( n.A[0], "i32" ); var x = Mem( p.P! )[p.L]; vals[n.Id] = n.Ty == "float" ? new Val { D = x } : new Val { L = (long)x }; break; }				case "atomicrmw": { var p = Get( n.A[0], "i32" ); var v = Get( n.A[1], "i32" ).L; var m = Mem( p.P! ); long old = (long)m[p.L]; m[p.L] = n.Pred switch { "umin" => Math.Min( (uint)old, (uint)v ), "umax" => Math.Max( (uint)old, (uint)v ), "add" => (uint)( old + v ), "xchg" => v, "min" => Math.Min( (int)old, (int)v ), "max" => Math.Max( (int)old, (int)v ), _ => throw new NotSupportedException( n.Pred ) }; vals[n.Id] = new Val { L = old }; break; }
				case "extractvalue": { var s = Get( n.A[0], "" ); vals[n.Id] = new Val { D = s.S![n.Comp], L = (long)s.S[n.Comp] }; break; }
				case "fadd": case "fsub": case "fmul": case "fdiv": case "frem":
					{
						double a = Get( n.A[0], n.Ty ).D, b = Get( n.A[1], n.Ty ).D;
						vals[n.Id] = new Val { D = n.Op switch { "fadd" => F( a + b ), "fsub" => F( a - b ), "fmul" => F( a * b ), "fdiv" => F( a / b ), _ => F( Math.IEEERemainder( a, b ) ) } };
						break;
					}
				case "fcmp":
					{
						double a = Get( n.A[0], "float" ).D, b = Get( n.A[1], "float" ).D; bool un = double.IsNaN( a ) || double.IsNaN( b );
						bool r = n.Pred switch { "olt" => a < b, "ogt" => a > b, "ole" => a <= b, "oge" => a >= b, "oeq" => a == b, "one" => a != b && !un, "ult" => un || a < b, "ugt" => un || a > b, "ule" => un || a <= b, "uge" => un || a >= b, "une" => un || a != b, "ueq" => un || a == b, "ord" => !un, "uno" => un, _ => throw new NotSupportedException( n.Pred ) };
						vals[n.Id] = new Val { L = r ? 1 : 0 }; break;
					}
				case "icmp":
					{
						long a = Get( n.A[0], n.Ty ).L, b = Get( n.A[1], n.Ty ).L;
						bool r = n.Pred switch { "eq" => a == b, "ne" => a != b, "slt" => a < b, "sgt" => a > b, "sle" => a <= b, "sge" => a >= b, "ult" => (uint)a < (uint)b, "ugt" => (uint)a > (uint)b, "ule" => (uint)a <= (uint)b, "uge" => (uint)a >= (uint)b, _ => throw new NotSupportedException( n.Pred ) };
						vals[n.Id] = new Val { L = r ? 1 : 0 }; break;
					}
				case "add": case "sub": case "mul": case "and": case "or": case "xor": case "shl": case "lshr": case "ashr": case "sdiv": case "udiv": case "srem": case "urem":
					{
						long a = Get( n.A[0], n.Ty ).L, b = Get( n.A[1], n.Ty ).L;
						if ( n.Ty == "i32" ) { a = (int)a; }
						long r = n.Op switch
						{
							"add" => a + b, "sub" => a - b, "mul" => a * b, "and" => a & b, "or" => a | b, "xor" => a ^ b, "shl" => a << (int)( b & 31 ),
							"lshr" => n.Ty == "i32" ? (long)( (uint)a >> (int)( b & 31 ) ) : (long)( (ulong)a >> (int)( b & 63 ) ), "ashr" => a >> (int)( b & 31 ),
							"sdiv" => b == 0 ? 0 : a / b, "udiv" => b == 0 ? 0 : (long)( (uint)a / (uint)b ), "srem" => b == 0 ? 0 : a % b, _ => b == 0 ? 0 : (long)( (uint)a % (uint)b )
						};
						vals[n.Id] = new Val { L = Wrap( r, n.Ty ) }; break;
					}
				case "select": { bool c = Get( n.A[0], "i1" ).L != 0; var v = Get( c ? n.A[1] : n.A[2], n.Ty ); vals[n.Id] = new Val { D = v.D, L = v.L }; break; }
				case "zext": vals[n.Id] = new Val { L = Get( n.A[0], n.AT[0] ).L & ( n.AT[0] == "i1" ? 1 : n.AT[0] == "i8" ? 0xFF : 0xFFFFFFFF ) }; break;
				case "sext": vals[n.Id] = new Val { L = Get( n.A[0], n.AT[0] ).L }; break;
				case "sitofp": vals[n.Id] = new Val { D = F( (int)Get( n.A[0], n.AT[0] ).L ) }; break;
				case "uitofp": vals[n.Id] = new Val { D = F( (uint)Get( n.A[0], n.AT[0] ).L ) }; break;
				case "fptosi": vals[n.Id] = new Val { L = Wrap( (long)Math.Truncate( Get( n.A[0], n.AT[0] ).D ), n.Ty ) }; break;
				case "fptoui": vals[n.Id] = new Val { L = Wrap( (long)Math.Max( 0, Math.Truncate( Get( n.A[0], n.AT[0] ).D ) ), n.Ty ) }; break;
				case "bitcast":
					{
						var s = Get( n.A[0], n.AT[0] );
						vals[n.Id] = n.Ty == "float" ? new Val { D = BitConverter.Int32BitsToSingle( (int)s.L ) } : new Val { L = BitConverter.SingleToInt32Bits( (float)s.D ) };
						break;
					}
				case "call": Call( n ); break;
				default: res.Aborted = "op " + n.Op; return res;
			}
			pc = next;
			if ( pc >= f.All.Count ) break;
		}
		res.Steps = steps;
		return res;

		void Call( Ins n )
		{
			var c = n.Callee;
			if ( c.StartsWith( "llvm." ) ) return;
			double X( int i ) => Get( n.A[i], "float" ).D;
			long I( int i ) => Get( n.A[i], "i32" ).L;
			if ( c.StartsWith( "dx.op.createHandleFromBinding" ) )
			{
				int cls = int.Parse( Regex.Match( n.A[1], @"i8 (\d)" ).Groups[1].Value );
				int reg = (int)I( 2 );
				vals[n.Id] = new Val { L = cls * 100000L + reg }; return;
			}
			if ( c.StartsWith( "dx.op.annotateHandle" ) ) { vals[n.Id] = new Val { L = Get( n.A[1], "" ).L }; return; }
			string name = Regex.Match( n.Comment, @"^(\w+)" ).Groups[1].Value;
			if ( c.StartsWith( "dx.op.cbufferLoadLegacy" ) )
			{
				var h = Get( n.A[1], "" ).L; int slot = (int)( h % 100000 ), row = (int)I( 2 ); bool asInt = c.EndsWith( ".i32" );
				var s = new double[4]; for ( int k = 0; k < 4; k++ ) s[k] = env.CBuf( slot, row, k, asInt );
				vals[n.Id] = new Val { S = s }; return;
			}
			if ( c.StartsWith( "dx.op.unary" ) )
			{
				double x = X( 1 ); double r;
				switch ( name )
				{
					case "FAbs": r = Math.Abs( x ); break; case "Saturate": r = double.IsNaN( x ) ? 0 : Math.Clamp( x, 0, 1 ); break;
					case "Cos": r = Math.Cos( x ); break; case "Sin": r = Math.Sin( x ); break; case "Acos": r = Math.Acos( x ); break;
					case "Exp": r = Math.Pow( 2, x ); break; case "Log": r = Math.Log2( x ); break; case "Sqrt": r = Math.Sqrt( x ); break;
					case "Rsqrt": r = 1 / Math.Sqrt( x ); break; case "Frc": r = x - Math.Floor( x ); break;
					case "Round_ni": r = Math.Floor( x ); break; case "Round_z": r = Math.Truncate( x ); break; case "Round_ne": r = Math.Round( x, MidpointRounding.ToEven ); break; case "Round_pi": r = Math.Ceiling( x ); break;
					case "DerivCoarseX": case "DerivCoarseY": r = 0; break;
					default: res.Aborted = "unary " + name; r = 0; break;
				}
				vals[n.Id] = new Val { D = F( r ) }; return;
			}
			if ( c.StartsWith( "dx.op.isSpecialFloat" ) ) { vals[n.Id] = new Val { L = double.IsNaN( X( 1 ) ) ? 1 : 0 }; return; }
			if ( c.StartsWith( "dx.op.binary.f32" ) ) { double a = X( 1 ), b = X( 2 ); vals[n.Id] = new Val { D = name == "FMax" ? ( double.IsNaN( a ) ? b : double.IsNaN( b ) ? a : Math.Max( a, b ) ) : ( double.IsNaN( a ) ? b : double.IsNaN( b ) ? a : Math.Min( a, b ) ) }; return; }
			if ( c.StartsWith( "dx.op.binary.i32" ) ) { long a = (int)I( 1 ), b = (int)I( 2 ); vals[n.Id] = new Val { L = name == "IMax" ? Math.Max( a, b ) : Math.Min( a, b ) }; return; }
			if ( c.StartsWith( "dx.op.tertiary.f32" ) ) { vals[n.Id] = new Val { D = F( X( 1 ) * X( 2 ) + X( 3 ) ) }; return; }
			if ( c.StartsWith( "dx.op.dot2" ) ) { vals[n.Id] = new Val { D = F( X( 1 ) * X( 3 ) + X( 2 ) * X( 4 ) ) }; return; }
			if ( c.StartsWith( "dx.op.dot3" ) ) { vals[n.Id] = new Val { D = F( X( 1 ) * X( 4 ) + X( 2 ) * X( 5 ) + X( 3 ) * X( 6 ) ) }; return; }
			if ( c.StartsWith( "dx.op.dot4" ) ) { vals[n.Id] = new Val { D = F( X( 1 ) * X( 5 ) + X( 2 ) * X( 6 ) + X( 3 ) * X( 7 ) + X( 4 ) * X( 8 ) ) }; return; }
			if ( c.StartsWith( "dx.op.loadInput" ) ) { int el = (int)I( 1 ), comp = (int)I( 3 ); vals[n.Id] = c.EndsWith( ".f32" ) ? new Val { D = F( env.Input( el, comp ) ) } : new Val { L = (long)env.Input( el, comp ) }; return; }
			if ( c.StartsWith( "dx.op.storeOutput" ) ) { res.Outputs[( (int)I( 1 ), (int)I( 3 ) )] = X( 4 ); return; }
			if ( c.StartsWith( "dx.op.barrier" ) || c.StartsWith( "dx.op.rawBufferStore" ) ) return;
			if ( c.StartsWith( "dx.op.groupId" ) ) { vals[n.Id] = new Val { L = (long)env.GroupId( (int)I( 1 ) ) }; return; }
			if ( c.StartsWith( "dx.op.threadIdInGroup" ) ) { vals[n.Id] = new Val { L = (long)env.GroupThread( (int)I( 1 ) ) }; return; }
			if ( c.StartsWith( "dx.op.threadId" ) ) { vals[n.Id] = new Val { L = (long)env.ThreadId( (int)I( 1 ) ) }; return; }
			if ( c.StartsWith( "dx.op.discard" ) ) { if ( Get( n.A[1], "i1" ).L != 0 ) { res.Discarded = true; } return; }
			if ( c.StartsWith( "dx.op.textureStore" ) )
			{
				int slot = (int)( Get( n.A[1], "" ).L % 100000 );
				for ( int k = 0; k < 4; k++ ) res.UavStores[( slot, (int)I( 2 ), (int)I( 3 ), k )] = X( 5 + k );
				return;
			}
			if ( c.StartsWith( "dx.op.textureLoad" ) || c.StartsWith( "dx.op.rawBufferLoad" ) || c.StartsWith( "dx.op.sample" ) || c.StartsWith( "dx.op.getDimensions" ) )
			{
				int slot = (int)( Get( n.A[1], "" ).L % 100000 );
				bool asInt = c.EndsWith( ".i32" );
				double[] coord;
				if ( c.StartsWith( "dx.op.textureLoad" ) ) coord = new[] { (double)I( 2 ), I( 3 ), I( 4 ), I( 5 ) };
				else if ( c.StartsWith( "dx.op.rawBufferLoad" ) ) coord = new[] { (double)I( 2 ), I( 3 ) };
				else if ( c.StartsWith( "dx.op.getDimensions" ) ) coord = new[] { (double)I( 2 ) };
				else coord = new[] { X( 3 ), X( 4 ), X( 5 ), X( 6 ) }; // sample variants: coordinates follow (texture, sampler)
				if ( c.StartsWith( "dx.op.sampleCmp" ) ) coord = new[] { X( 3 ), X( 4 ), X( 5 ), X( 10 ) };
				string op = c.StartsWith( "dx.op.sampleCmp" ) ? "cmp" : c.StartsWith( "dx.op.sampleLevel" ) ? "lod" : c.StartsWith( "dx.op.sample" ) ? "sample" : c.StartsWith( "dx.op.rawBufferLoad" ) ? "raw" : c.StartsWith( "dx.op.getDimensions" ) ? "dim" : "load";
				if ( c.StartsWith( "dx.op.sampleCmp" ) ) { var sv = new double[5]; sv[0] = env.Tex( slot, op, coord, 0, false ); vals[n.Id] = new Val { D = sv[0], S = new[] { sv[0], sv[0], sv[0], sv[0], 0 } }; res.Reads.Add( (op, slot, coord) ); return; }
				var s = new double[5];
				for ( int k = 0; k < 4; k++ ) s[k] = env.Tex( slot, op, coord, k, asInt );
				res.Reads.Add( (op, slot, coord) );
				vals[n.Id] = new Val { S = s }; return;
			}
			res.Aborted = "call " + c;
		}
	}
}
