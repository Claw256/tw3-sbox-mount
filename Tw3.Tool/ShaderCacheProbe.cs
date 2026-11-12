using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

/// <summary>
/// Container probe for the compiled shader caches in content0.
///
/// staticshaderDx12_0.cache (no file header; entries back to back, then a footer):
///   key[16] | u32 payloadLen | u64 dxbcLen | DXBC (dxbcLen bytes) | extra (payloadLen - 8 - dxbcLen bytes, starts with 'RPMC')
///   entry size = 20 + payloadLen. Footer = zero padding, u32 count, 16 bytes, 'RDHS', u32 5.
/// shaderdx12_0.cache / .cachecutted (no file header; entries back to back, then a footer):
///   key[8] | u8 method (1 = zlib) | u32 uncompressedLen | u32 compressedLen | zlib stream (78 DA)
///   entry size = 17 + compressedLen. Footer in the last 80 bytes, ends with 'RDHS', u32 5.
/// </summary>
static class ShaderCacheProbe
{
	public sealed class Entry
	{
		public long Offset;
		public long Size;
		public byte[] Key = Array.Empty<byte>();
		public long DxbcOffset;     // static: offset of the DXBC in the file; dynamic: -1
		public long DxbcLen;        // static: dxbcLen; dynamic: -
		public long ExtraLen;       // static: bytes after the DXBC
		public int Method;          // dynamic
		public uint Usize, Csize;   // dynamic
		public string KeyHex => Convert.ToHexString( Key ).ToLowerInvariant();
	}

	public static bool IsStatic( FileStream fs )
	{
		var b = new byte[32];
		fs.Position = 0;
		fs.ReadExactly( b );
		return b[28] == 'D' && b[29] == 'X' && b[30] == 'B' && b[31] == 'C';
	}

	// Walks the whole file; returns entries and the offset where the entry area stopped.
	static List<Entry> Walk( FileStream fs, bool isStatic, out long end, out string stopReason )
	{
		var list = new List<Entry>();
		long len = fs.Length;
		long pos = 0;
		stopReason = "eof";
		var hdr = new byte[28];
		while ( true )
		{
			if ( isStatic )
			{
				if ( pos + 28 > len ) { stopReason = "short header"; break; }
				fs.Position = pos;
				fs.ReadExactly( hdr );
				uint payload = BinaryPrimitives.ReadUInt32LittleEndian( hdr.AsSpan( 16 ) );
				ulong dxbc = BinaryPrimitives.ReadUInt64LittleEndian( hdr.AsSpan( 20 ) );
				long size = 20 + (long)payload;
				bool ok = hdr[0] != 0 || hdr[1] != 0; // footer starts in zero padding
				if ( !ok || payload < 8 || (long)dxbc + 8 > payload || pos + size > len ) { stopReason = $"bad entry header at 0x{pos:X}"; break; }
				if ( hdr[24] != 'D' ) { }
				list.Add( new Entry { Offset = pos, Size = size, Key = hdr.AsSpan( 0, 16 ).ToArray(), DxbcOffset = pos + 28, DxbcLen = (long)dxbc, ExtraLen = payload - 8 - (long)dxbc } );
				pos += size;
			}
			else
			{
				if ( pos + 17 > len ) { stopReason = "short header"; break; }
				fs.Position = pos;
				fs.ReadExactly( hdr.AsSpan( 0, 17 ) );
				uint us = BinaryPrimitives.ReadUInt32LittleEndian( hdr.AsSpan( 9 ) );
				uint cs = BinaryPrimitives.ReadUInt32LittleEndian( hdr.AsSpan( 13 ) );
				long size = 17 + (long)cs;
				if ( hdr[8] != 1 || cs == 0 || pos + size > len ) { stopReason = $"bad entry header at 0x{pos:X}"; break; }
				list.Add( new Entry { Offset = pos, Size = size, Key = hdr.AsSpan( 0, 8 ).ToArray(), DxbcOffset = -1, Method = hdr[8], Usize = us, Csize = cs } );
				pos += size;
			}
		}
		end = pos;
		return list;
	}

	// Returns the DXBC blob; extra receives the bytes after it (static: the 'RPMC' section; dynamic: whatever follows inside the inflated payload)
	static byte[] ReadBlob( FileStream fs, Entry e ) => ReadBlob( fs, e, out _ );

	static byte[] ReadBlob( FileStream fs, Entry e, out byte[] extra )
	{
		extra = Array.Empty<byte>();
		if ( e.DxbcOffset >= 0 )
		{
			var b = new byte[e.DxbcLen];
			fs.Position = e.DxbcOffset;
			fs.ReadExactly( b );
			extra = new byte[e.ExtraLen];
			fs.ReadExactly( extra );
			return b;
		}
		var comp = new byte[e.Csize];
		fs.Position = e.Offset + 17;
		fs.ReadExactly( comp );
		using var z = new ZLibStream( new MemoryStream( comp ), CompressionMode.Decompress );
		var outp = new byte[e.Usize];
		z.ReadExactly( outp );
		if ( z.ReadByte() != -1 ) throw new InvalidDataException( "inflate produced more than Usize" );
		if ( outp.Length < 8 ) throw new InvalidDataException( "payload < 8 bytes" );
		ulong dl = BinaryPrimitives.ReadUInt64LittleEndian( outp );
		if ( dl + 8 > (ulong)outp.Length ) throw new InvalidDataException( "dxbcLen exceeds payload" );
		extra = outp.AsSpan( 8 + (int)dl ).ToArray();
		return outp.AsSpan( 8, (int)dl ).ToArray();
	}

	static readonly string[] StageNames = { "PS", "VS", "GS", "HS", "DS", "CS", "MS", "AS" };

	// Returns "" when the DXBC header is fine, else a problem key. stage = program version kind from the DXIL part (-1 if none), psvStage from PSV0.
	static string CheckDxbc( byte[] b, out int stage, out int psvStage, out string sm )
	{
		stage = -1; psvStage = -1; sm = "";
		if ( b.Length < 32 ) return "dxbc too short";
		if ( b[0] != 'D' || b[1] != 'X' || b[2] != 'B' || b[3] != 'C' ) return "no DXBC magic";
		uint total = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 24 ) );
		if ( total != b.Length ) return "dxbc size field != blob length";
		uint parts = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 28 ) );
		if ( 32 + parts * 4 > b.Length ) return "part table out of range";
		for ( int i = 0; i < parts; i++ )
		{
			uint po = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 32 + i * 4 ) );
			if ( po + 8 > b.Length ) return "part offset out of range";
			var fourcc = Encoding.ASCII.GetString( b, (int)po, 4 );
			uint ps = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( (int)po + 4 ) );
			if ( po + 8 + ps > b.Length ) return "part size out of range";
			if ( fourcc == "DXIL" && ps >= 4 )
			{
				uint v = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( (int)po + 8 ) );
				stage = (int)(v >> 16);
				sm = $"{(v >> 4) & 0xF}_{v & 0xF}";
			}
			else if ( fourcc == "PSV0" && ps >= 4 + 24 + 1 )
			{
				psvStage = b[po + 8 + 4 + 24];
			}
		}
		return "";
	}

	// DXIL program version kind: 0 PS, 1 VS, 2 GS, 3 HS, 4 DS, 5 CS, 6 library (raytracing); PSV0 reports library as 6 too
	static string StageName( int s ) => s == 6 ? "LIB" : s >= 0 && s < StageNames.Length ? StageNames[s] : "?" + s;

	// Tw3.Tool shader-cache-list <cache> [max]: parse the whole file, check consistency, print counts and the first entries
	public static int List( string path, int max )
	{
		using var fs = File.OpenRead( path );
		bool isStatic = IsStatic( fs );
		var entries = Walk( fs, isStatic, out long end, out var stop );
		Console.WriteLine( $"{path}: {fs.Length} bytes, layout={(isStatic ? "static (key16,len,u64 dxbcLen,DXBC,extra)" : "dynamic (key8,method,usize,csize,zlib)")}" );
		Console.WriteLine( $"entries={entries.Count} entry area ends at 0x{end:X} ({fs.Length - end} bytes tail) stop='{stop}'" );

		// tiling: entries must be contiguous from 0 to end
		long expect = 0; bool tiled = true;
		foreach ( var e in entries ) { if ( e.Offset != expect ) { tiled = false; break; } expect += e.Size; }
		Console.WriteLine( $"tiling contiguous 0..0x{end:X}: {tiled}" );

		// tail dump
		fs.Position = end;
		var tail = new byte[fs.Length - end];
		fs.ReadExactly( tail );
		int nz = 0; foreach ( var t in tail ) if ( t != 0 ) nz++;
		Console.WriteLine( $"tail nonzero bytes={nz}; last 48: {Convert.ToHexString( tail.AsSpan( Math.Max( 0, tail.Length - 48 ) ) )}" );
		if ( tail.Length >= 8 ) Console.WriteLine( $"tail ends with '{Encoding.ASCII.GetString( tail, tail.Length - 8, 4 )}' version {BinaryPrimitives.ReadUInt32LittleEndian( tail.AsSpan( tail.Length - 4 ) )}" );

		if ( isStatic && tail.Length == 28 )
			Console.WriteLine( $"static footer: count={BinaryPrimitives.ReadUInt32LittleEndian( tail )} (entries parsed {entries.Count}), hash16={Convert.ToHexString( tail.AsSpan( 4, 16 ) )}" );
		if ( !isStatic )
		{
			// last 64 bytes: u32 x6, u64 x4, 'RDHS', u32 5.  Observed: [4]=entry count, [8]=0, [9]=entry area end, [10]=metadata length, [11]=entry area end again
			var f = tail.AsSpan( tail.Length - 64 );
			var u32 = new uint[6];
			for ( int i = 0; i < 6; i++ ) u32[i] = BinaryPrimitives.ReadUInt32LittleEndian( f.Slice( i * 4 ) );
			var u64 = new ulong[4];
			for ( int i = 0; i < 4; i++ ) u64[i] = BinaryPrimitives.ReadUInt64LittleEndian( f.Slice( 24 + i * 8 ) );
			Console.WriteLine( $"dynamic footer u32s: {string.Join( ", ", u32 )}; u64s: {string.Join( ", ", u64.Select( v => "0x" + v.ToString( "X" ) ) )}" );
			Console.WriteLine( $"footer entry count == parsed entries: {u32[4] == entries.Count}; footer u64[1] == entry area end: {u64[1] == (ulong)end}; u64[3] == entry area end: {u64[3] == (ulong)end}; u64[2] (metadata len) = {u64[2]}, end + len = {end + (long)u64[2]} (file length {fs.Length})" );
		}
		var keys = new HashSet<string>();
		int dupKeys = 0;
		var problems = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		var stages = new Dictionary<string, int>();
		var models = new Dictionary<string, int>();
		void Problem( string k, Entry e ) { problems[k] = problems.GetValueOrDefault( k ) + 1; examples.TryAdd( k, e.KeyHex ); }
		long totalBlob = 0, extraRpmc = 0, extraOther = 0, empty = 0, stubs = 0;
		int shown = 0;
		foreach ( var e in entries )
		{
			if ( !keys.Add( e.KeyHex ) ) dupKeys++;
			byte[] blob;
			if ( !isStatic && e.Usize == 24 ) { stubs++; continue; }   // 24-byte stub payloads (three u64s), no shader
			byte[] extra;
			try { blob = ReadBlob( fs, e, out extra ); }
			catch ( Exception ex ) { Problem( "read/inflate: " + ex.Message, e ); continue; }
			totalBlob += blob.Length;
			if ( !isStatic && 8 + blob.Length + extra.Length != e.Usize ) Problem( "usize != 8 + dxbcLen + extra", e );
			if ( blob.Length == 0 ) { empty++; continue; }
			if ( extra.Length >= 4 && extra[0] == 'R' && extra[1] == 'P' && extra[2] == 'M' && extra[3] == 'C' ) extraRpmc++; else extraOther++;
			var p = CheckDxbc( blob, out int stage, out int psv, out var sm );
			if ( p != "" ) { Problem( p, e ); if ( blob.Length >= 4 ) stages["not-dxbc"] = stages.GetValueOrDefault( "not-dxbc" ) + 1; continue; }
			if ( stage != psv && !(stage == 6 && psv == -1) ) Problem( $"DXIL kind {StageName( stage )} != PSV0 stage byte {psv}", e );
			var sn = StageName( stage );
			stages[sn] = stages.GetValueOrDefault( sn ) + 1;
			models[sm] = models.GetValueOrDefault( sm ) + 1;
			if ( max != 0 && shown < max )
			{
				shown++;
				Console.WriteLine( $"  0x{e.Offset:X8} key={e.KeyHex} size={e.Size} " + (isStatic ? $"dxbc={e.DxbcLen} extra={e.ExtraLen}" : $"usize={e.Usize} csize={e.Csize}") + $" {sn} sm{sm}" );
			}
		}
		Console.WriteLine( $"duplicate keys={dupKeys}, total blob bytes={totalBlob}" );
		Console.WriteLine( $"stub entries (usize 24): {stubs}; empty DXBC (dxbcLen 0, not stubs): {empty}; extra section starts with RPMC: {extraRpmc}, other: {extraOther}" );
		Console.WriteLine( "stages: " + string.Join( ", ", stages.OrderBy( s => s.Key ).Select( s => $"{s.Key}={s.Value}" ) ) );
		Console.WriteLine( "shader models: " + string.Join( ", ", models.OrderBy( s => s.Key ).Select( s => $"{s.Key}={s.Value}" ) ) );
		if ( problems.Count == 0 ) Console.WriteLine( "no consistency problems" );
		foreach ( var (k, v) in problems ) Console.WriteLine( $"PROBLEM {k}: {v} (e.g. key {examples[k]})" );
		return problems.Count == 0 && tiled ? 0 : 1;
	}

	// Tw3.Tool shader-cache-dump <cache> <keyhex>: print the entry header and the first bytes of its inflated payload (for odd entries)
	public static int Dump( string path, string keyHex )
	{
		using var fs = File.OpenRead( path );
		var entries = Walk( fs, IsStatic( fs ), out _, out _ );
		var e = entries.FirstOrDefault( x => x.KeyHex == keyHex.ToLowerInvariant() );
		if ( e == null ) { Console.WriteLine( "no such key" ); return 1; }
		Console.WriteLine( $"offset 0x{e.Offset:X} size {e.Size} usize {e.Usize} csize {e.Csize}" );
		var comp = new byte[e.Csize];
		fs.Position = e.Offset + 17;
		fs.ReadExactly( comp );
		using var z = new ZLibStream( new MemoryStream( comp ), CompressionMode.Decompress );
		var outp = new byte[e.Usize];
		z.ReadExactly( outp );
		Console.WriteLine( Convert.ToHexString( outp.AsSpan( 0, Math.Min( 128, outp.Length ) ) ) );
		return 0;
	}

	// Tw3.Tool shader-cache-extract <cache> <outDir> [max]: write each blob as <keyhex>.dxbc
	public static int Extract( string path, string outDir, int max )
	{
		using var fs = File.OpenRead( path );
		bool isStatic = IsStatic( fs );
		var entries = Walk( fs, isStatic, out _, out _ );
		Directory.CreateDirectory( outDir );
		int n = 0, bad = 0, skipped = 0;
		foreach ( var e in entries )
		{
			if ( max > 0 && n >= max ) break;
			if ( !isStatic && e.Usize == 24 ) { skipped++; continue; }
			try
			{
				var blob = ReadBlob( fs, e );
				if ( blob.Length == 0 ) { skipped++; continue; }
				if ( CheckDxbc( blob, out _, out _, out _ ) != "" ) bad++;
				File.WriteAllBytes( Path.Combine( outDir, e.KeyHex + ".dxbc" ), blob );
				n++;
			}
			catch ( Exception ex ) { Console.WriteLine( $"{e.KeyHex}: {ex.Message}" ); bad++; }
		}
		Console.WriteLine( $"extracted {n} blobs ({bad} problems, {skipped} stub/empty entries skipped) to {outDir}" );
		return bad == 0 ? 0 : 1;
	}

	const string StaticCachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\staticshaderDx12_0.cache";
	const string DxcPath = @"C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\dxc.exe";

	// Tw3.Tool shader-static-scan <outDir>: disassemble every shader of staticshaderDx12_0.cache with dxc (text stays in outDir, in the scratchpad)
	// and print one summary line per shader: stage, instruction count, texture sample kinds, render targets, whether it contains the
	// gamma constants 2.2 and 1/2.2 (0x40019999A0000000 / 0x3FDD1743E0000000), and the buffer registers it reads.
	public static int StaticScan( string outDir )
	{
		Directory.CreateDirectory( outDir );
		using var fs = File.OpenRead( StaticCachePath );
		var entries = Walk( fs, true, out _, out _ );
		var blobs = new List<(string Key, byte[] Blob)>();
		foreach ( var e in entries ) { var b = ReadBlob( fs, e ); if ( b.Length > 0 ) blobs.Add( (e.KeyHex, b) ); }
		var lines = new string[blobs.Count];
		Parallel.For( 0, blobs.Count, new ParallelOptions { MaxDegreeOfParallelism = 6 }, i =>
		{
			var (key, blob) = blobs[i];
			var ll = Path.Combine( outDir, key + ".ll" );
			if ( !File.Exists( ll ) || new FileInfo( ll ).Length < 100 )
			{
				var dxbc = Path.Combine( outDir, key + ".dxbc" );
				File.WriteAllBytes( dxbc, blob );
				var psi = new System.Diagnostics.ProcessStartInfo( DxcPath, $"-dumpbin \"{dxbc}\"" ) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
				using var p = System.Diagnostics.Process.Start( psi )!;
				var err = p.StandardError.ReadToEndAsync();
				var text = p.StandardOutput.ReadToEnd();
				p.WaitForExit();
				File.Delete( dxbc );
				if ( text.Length < 100 ) { lines[i] = key + "	dxc failed"; return; }
				File.WriteAllText( ll, text );
			}
			var t = File.ReadAllText( ll );
			CheckDxbc( blob, out int stage, out _, out _ );
			int Count( string needle ) { int n = 0, at = 0; while ( ( at = t.IndexOf( needle, at, StringComparison.Ordinal ) ) >= 0 ) { n++; at += needle.Length; } return n; }
			var cbs = System.Text.RegularExpressions.Regex.Matches( t, @"cbufferLoadLegacy\.f32\(i32 59, %dx.types.Handle %\d+, i32 (\d+)" ).Count;
			int targets = System.Text.RegularExpressions.Regex.Matches( t, @"^; SV_Target\s+(\d+)", System.Text.RegularExpressions.RegexOptions.Multiline ).Count;
			lines[i] = $"{key}	{StageName( stage )}	ins {Count( " = " )}	sample {Count( "dx.op.sample.f32" )} bias {Count( "dx.op.sampleBias" )} lod {Count( "dx.op.sampleLevel" )} cmp {Count( "dx.op.sampleCmp" )} load {Count( "dx.op.textureLoad" )} rawbuf {Count( "dx.op.rawBufferLoad" )}	SV_Target {targets}	gamma {( t.Contains( "0x40019999A0000000" ) ? "2.2" : "-" )}/{( t.Contains( "0x3FDD1743E0000000" ) ? "0.4545" : "-" )}	cbload {cbs}";
		} );
		foreach ( var l in lines ) Console.WriteLine( l );
		return 0;
	}
}
