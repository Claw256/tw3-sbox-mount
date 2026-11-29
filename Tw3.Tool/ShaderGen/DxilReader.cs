using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// DxilReader: the dxc dump cache (DXBC from shaderdx12_0.cache -> dxc -dumpbin -> .ll text in the scratch dir) and the LLVM IR parser. IR model: IrInstruction, IrFunction.
internal sealed class IrInstruction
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

internal sealed class IrFunction
{
	public List<IrInstruction> All = new();
	public Dictionary<int, IrInstruction> ById = new();
	public List<string> Order = new();
	public Dictionary<string, List<IrInstruction>> Blocks = new();
	public Dictionary<string, List<string>> Succ = new();
	public List<string> In = new();              // input signature element names (name+index), by element row
	public List<(string Name, int Index)> Out = new();
	public Dictionary<string, double[]> ConstArrays = new(); // global constant LUT arrays (e.g. @scales, @slopeThresholds)
	public string Text = "";
}

internal static class DxilReader
{
	internal static readonly HashSet<string> Flags = new() { "fast", "nnan", "ninf", "nsz", "arcp", "contract", "afn", "reassoc", "nuw", "nsw", "exact", "inbounds" };

	internal static List<string> SplitTop( string s )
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

	internal static IrFunction ParseIr( string text, string entry = "ps_main" )
	{
		var f = new IrFunction { Text = text };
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
			if ( !inFn )
			{
				if ( line.StartsWith( "@" ) )
				{
					var am = Regex.Match( line, @"^@(?:""\\01\?)?(\w+)[^=]*=\s*(?:internal\s+)?(?:unnamed_addr\s+)?constant\s+\[(\d+)\s+x\s+(float|i32)\]\s*\[([^\]]+)\]" );
					if ( am.Success )
					{
						var aname = am.Groups[1].Value;
						char aty = am.Groups[3].Value == "float" ? 'f' : 'i';
						var elems = am.Groups[4].Value.Split( ',' )
							.Select( e => e.Trim().Split( ' ', StringSplitOptions.RemoveEmptyEntries ) )
							.Where( parts => parts.Length >= 2 )
							.Select( parts => ParseLit( parts[^1], aty ) )
							.ToArray();
						if ( elems.Length > 0 ) f.ConstArrays[aname] = elems;
					}
				}
				if ( line.StartsWith( "define void @" + entry ) ) { inFn = true; f.Order.Add( "0" ); f.Blocks["0"] = new(); }
				continue;
			}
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

	internal static IrInstruction ParseIns( string line, string blk )
	{
		var ins = new IrInstruction { Blk = blk };
		var l = line.Trim();
		string comment = "";
		int sc = l.IndexOf( ';' );
		if ( sc >= 0 ) { comment = l[( sc + 1 )..].Trim(); l = l[..sc].Trim(); }
		// trailing instruction metadata such as ", !dx.precise !23" (present on precise FMad chains, mostly in vertex shaders)
		l = Regex.Replace( l, @"(,\s*![\w.]+\s+!\d+)+$", "" );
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

	internal static string StripFlags( string s )
	{
		while ( true )
		{
			var sp = s.IndexOf( ' ' );
			if ( sp > 0 && Flags.Contains( s[..sp] ) ) s = s[( sp + 1 )..]; else return s;
		}
	}

	internal static string LastTok( string s ) => s.Split( ' ', StringSplitOptions.RemoveEmptyEntries )[^1];

	internal static string FirstTok( string s ) => s.Split( ' ', StringSplitOptions.RemoveEmptyEntries )[0];

	internal static bool IsRef( string t, out int id ) { id = 0; return t.Length > 1 && t[0] == '%' && int.TryParse( t.AsSpan( 1 ), out id ); }

	internal static char TyChar( string ty ) => ty switch { "float" or "half" or "double" => 'f', "i1" => 'b', _ => 'i' };

	internal static double ParseLit( string tok, char t )
	{
		if ( tok == "undef" || tok == "zeroinitializer" ) return 0;
		if ( tok == "true" ) return 1;
		if ( tok == "false" ) return 0;
		if ( tok.StartsWith( "0x" ) ) return (double)(float)BitConverter.Int64BitsToDouble( long.Parse( tok.AsSpan( 2 ), NumberStyles.HexNumber, Inv ) );
		if ( t == 'f' ) return (double)(float)double.Parse( tok, Inv );
		return (double)long.Parse( tok, Inv );
	}

	internal static string Hex( ulong v ) => Convert.ToHexString( BitConverter.GetBytes( v ) ).ToLowerInvariant();

	internal static string DisassemblePs( ShaderMetaProbe.Cache c, ulong key, string? tw3Root = null, bool useDiskCache = true )
	{
		string? ll = null;
		string? dir = null;
		if ( useDiskCache )
		{
			dir = Path.Combine( Scratch, "alpha_cache" );
			Directory.CreateDirectory( dir );
			ll = Path.Combine( dir, Hex( key ) + ".ll" );
			if ( File.Exists( ll ) && new FileInfo( ll ).Length > 100 ) return File.ReadAllText( ll );
		}

		byte[]? blob;
		var cacheFile = string.IsNullOrWhiteSpace( c.FilePath ) ? CachePath : c.FilePath;
		using ( var fs = new FileStream( cacheFile, FileMode.Open, FileAccess.Read, FileShare.Read ) )
			blob = c.Entries.TryGetValue( key, out var e ) ? ShaderMetaProbe.ReadBlob( fs, e ) : null;
		if ( blob is null ) throw new InvalidDataException( "shader " + Hex( key ) + " missing or a stub" );

		// Prefer in-process dxcompiler.dll via IDxcCompiler3::Disassemble (zero subprocesses, zero temp files).
		var text = Tw3.ShaderGen.DxcDisassembler.Disassemble( blob, tw3Root );
		if ( text is { Length: >= 100 } )
		{
			if ( ll is not null ) File.WriteAllText( ll, text );
			return text;
		}

		// Fallback to dxc.exe CLI when dxcompiler.dll is unavailable.
		if ( !File.Exists( Dxc ) )
			throw new InvalidDataException( $"Failed to disassemble shader {Hex( key )}: DxcDisassembler unavailable and dxc.exe not found at {Dxc}" );

		dir ??= Path.Combine( Path.GetTempPath(), "tw3_dxil_fallback" );
		Directory.CreateDirectory( dir );
		var dxbc = Path.Combine( dir, $"{Hex( key )}_{Environment.CurrentManagedThreadId}.dxbc" );
		File.WriteAllBytes( dxbc, blob );
		try
		{
			var psi = new ProcessStartInfo( Dxc, $"-dumpbin \"{dxbc}\"" ) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
			using var p = Process.Start( psi )!;
			var errTask = p.StandardError.ReadToEndAsync();
			text = p.StandardOutput.ReadToEnd();
			p.WaitForExit();
			if ( text.Length < 100 ) throw new InvalidDataException( "dxc failed: " + errTask.Result );
			if ( ll is not null ) File.WriteAllText( ll, text );
			return text;
		}
		finally
		{
			try { File.Delete( dxbc ); } catch { }
		}
	}
}
