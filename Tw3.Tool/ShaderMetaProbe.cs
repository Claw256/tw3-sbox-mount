using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

/// <summary>
/// Probe for the metadata region of shaderdx12_0.cache (the bytes between the entry area and the 200-byte footer).
/// Record layout (little endian; see docs\FORMATS.md):
///   u32 tag | u32 graphId (FNV-1a32 of the lowercase backslash path) | u64 permHash | u64 pathConst | cr2wString path | u32 tag (again) |
///   u64 keys[9] | u32 nA | nA x 32 bytes | u32 nB | nB x 32 bytes | list1 | list2
///   cr2wString = u8 (bit7 set, bit6 = more, low 6 bits) [, u8 (bit7 = more, low 7 bits) ...], then that many ASCII bytes
///   list = u32 count, count x ( u8 len, name bytes, u8 slot )
///   keys[0] = vertex shader key, keys[1] = pixel shader key (0 when the pass has none); keys[2..8] are normally 0.
/// </summary>
static class ShaderMetaProbe
{
	const string CachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\shaderdx12_0.cache";

	public sealed class Rec
	{
		public long Offset;
		public int Size;
		public uint Tag, GraphId;
		public ulong PermHash, PathConst;
		public string Path = "";
		public ulong[] Keys = new ulong[9];
		public byte[][] ElemsA = Array.Empty<byte[]>(), ElemsB = Array.Empty<byte[]>();
		public List<(string Name, byte Slot)> List1 = new(), List2 = new();
	}

	public sealed class Cache
	{
		public string FilePath = CachePath;
		public Dictionary<ulong, (long Offset, uint Usize, uint Csize)> Entries = new();
		public long EntryEnd;
		public byte[] Region = Array.Empty<byte>();
		public byte[] Footer = Array.Empty<byte>();
		public List<Rec> Recs = new();
		public string Stop = "";
	}

	public static Cache Load( string? cachePath = null )
	{
		var path = string.IsNullOrWhiteSpace( cachePath ) ? CachePath : cachePath;
		var c = new Cache { FilePath = path };
		using var fs = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.Read );
		long pos = 0;
		var h = new byte[17];
		while ( pos + 17 <= fs.Length )
		{
			fs.Position = pos;
			fs.ReadExactly( h );
			uint us = BinaryPrimitives.ReadUInt32LittleEndian( h.AsSpan( 9 ) );
			uint cs = BinaryPrimitives.ReadUInt32LittleEndian( h.AsSpan( 13 ) );
			if ( h[8] != 1 || cs == 0 || pos + 17 + cs > fs.Length ) break;
			c.Entries[BinaryPrimitives.ReadUInt64LittleEndian( h )] = (pos, us, cs);
			pos += 17 + cs;
		}
		c.EntryEnd = pos;
		c.Footer = new byte[200];
		fs.Position = fs.Length - 200;
		fs.ReadExactly( c.Footer );
		c.Region = new byte[fs.Length - 200 - pos];
		fs.Position = pos;
		fs.ReadExactly( c.Region );
		return c;
	}

	static string ReadStr( byte[] r, ref int p )
	{
		byte b = r[p++];
		if ( (b & 0x80) == 0 ) throw new InvalidDataException( "string without bit 7" );
		int len = b & 0x3f;
		if ( (b & 0x40) != 0 )
		{
			int sh = 6; byte nb;
			do { nb = r[p++]; len |= (nb & 0x7f) << sh; sh += 7; } while ( (nb & 0x80) != 0 );
		}
		if ( len > 1000 ) throw new InvalidDataException( "string too long" );
		var s = Encoding.ASCII.GetString( r, p, len );
		p += len;
		return s;
	}

	static void ReadList( byte[] r, ref int p, List<(string, byte)> l )
	{
		uint n = BinaryPrimitives.ReadUInt32LittleEndian( r.AsSpan( p ) ); p += 4;
		if ( n > 1000 ) throw new InvalidDataException( "list count" );
		for ( int i = 0; i < n; i++ ) { int ln = r[p++]; if ( ln >= 0x80 ) throw new InvalidDataException( "name length >= 128" ); var s = Encoding.ASCII.GetString( r, p, ln ); p += ln; l.Add( (s, r[p++]) ); }
	}

	// Parses the whole region; sets Stop at the first violation
	public static void Parse( Cache c )
	{
		var r = c.Region;
		int pos = 0;
		while ( pos < r.Length )
		{
			int p = pos;
			var e = new Rec { Offset = pos };
			try
			{
				e.Tag = BinaryPrimitives.ReadUInt32LittleEndian( r.AsSpan( p ) );
				e.GraphId = BinaryPrimitives.ReadUInt32LittleEndian( r.AsSpan( p + 4 ) );
				e.PermHash = BinaryPrimitives.ReadUInt64LittleEndian( r.AsSpan( p + 8 ) );
				e.PathConst = BinaryPrimitives.ReadUInt64LittleEndian( r.AsSpan( p + 16 ) );
				p += 24;
				e.Path = ReadStr( r, ref p );
				if ( BinaryPrimitives.ReadUInt32LittleEndian( r.AsSpan( p ) ) != e.Tag ) throw new InvalidDataException( "tag repeat mismatch" );
				p += 4;
				for ( int i = 0; i < 9; i++ ) { e.Keys[i] = BinaryPrimitives.ReadUInt64LittleEndian( r.AsSpan( p ) ); p += 8; }
				for ( int g = 0; g < 2; g++ )
				{
					uint n = BinaryPrimitives.ReadUInt32LittleEndian( r.AsSpan( p ) ); p += 4;
					if ( n > 100 ) throw new InvalidDataException( "elem count" );
					var arr = new byte[n][];
					for ( int i = 0; i < n; i++ ) { arr[i] = r.AsSpan( p, 32 ).ToArray(); p += 32; }
					if ( g == 0 ) e.ElemsA = arr; else e.ElemsB = arr;
				}
				ReadList( r, ref p, e.List1 );
				ReadList( r, ref p, e.List2 );
			}
			catch ( Exception ex ) { c.Stop = $"record {c.Recs.Count} at 0x{pos:X}: {ex.Message}"; return; }
			e.Size = p - pos;
			c.Recs.Add( e );
			pos = p;
		}
	}

	// ---- DXBC helpers ----
	static readonly string[] StageNames = { "PS", "VS", "GS", "HS", "DS", "CS", "LIB" };

	public static byte[]? ReadBlob( FileStream fs, (long Offset, uint Usize, uint Csize) e )
	{
		if ( e.Usize == 24 ) return null;
		var comp = new byte[e.Csize];
		fs.Position = e.Offset + 17;
		fs.ReadExactly( comp );
		using var z = new ZLibStream( new MemoryStream( comp ), CompressionMode.Decompress );
		var outp = new byte[e.Usize];
		z.ReadExactly( outp );
		ulong dl = BinaryPrimitives.ReadUInt64LittleEndian( outp );
		if ( dl == 0 || dl + 8 > (ulong)outp.Length ) return null;
		return outp.AsSpan( 8, (int)dl ).ToArray();
	}

	public static string StageOf( byte[] b )
	{
		if ( b.Length < 32 || b[0] != 'D' ) return "?";
		uint parts = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 28 ) );
		for ( int i = 0; i < parts; i++ )
		{
			uint po = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 32 + i * 4 ) );
			if ( b[po] == 'D' && b[po + 1] == 'X' && b[po + 2] == 'I' && b[po + 3] == 'L' )
			{
				uint v = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( (int)po + 8 ) );
				int s = (int)(v >> 16);
				return s < StageNames.Length ? StageNames[s] : "?" + s;
			}
		}
		return "?";
	}

	static Dictionary<ulong, string> StageMap( Cache c, IEnumerable<ulong> keys )
	{
		var m = new Dictionary<ulong, string>();
		using var fs = File.OpenRead( CachePath );
		foreach ( var k in keys )
		{
			if ( k == 0 || m.ContainsKey( k ) ) continue;
			if ( !c.Entries.TryGetValue( k, out var e ) ) { m[k] = "MISSING"; continue; }
			var b = ReadBlob( fs, e );
			m[k] = b == null ? "stub" : StageOf( b );
		}
		return m;
	}

	// 8-byte value as hex in file byte order (same spelling as shader-cache-list / -extract)
	static string Hex( ulong v ) => Convert.ToHexString( BitConverter.GetBytes( v ) ).ToLowerInvariant();

	// Tw3.Tool shader-meta-list <graph path substring> [max]
	public static int List( string sub, int max )
	{
		var c = Load();
		Parse( c );
		if ( c.Stop != "" ) { Console.WriteLine( "parse stopped: " + c.Stop ); return 1; }
		var hit = c.Recs.Where( x => x.Path.Contains( sub, StringComparison.OrdinalIgnoreCase ) ).ToList();
		Console.WriteLine( $"{hit.Count} records, {hit.Select( x => x.Path ).Distinct().Count()} graph paths match '{sub}'" );
		var stages = StageMap( c, hit.Take( max ).SelectMany( x => x.Keys ) );
		int shown = 0;
		foreach ( var x in hit )
		{
			if ( shown++ >= max ) break;
			var ks = string.Join( " ", Enumerable.Range( 0, 9 ).Where( i => x.Keys[i] != 0 ).Select( i => $"k{i}={Hex( x.Keys[i] )}({stages[x.Keys[i]]})" ) );
			Console.WriteLine( $"tag=0x{x.Tag:X} graph=0x{x.GraphId:X8} perm={Hex( x.PermHash )} {x.Path}" );
			Console.WriteLine( $"   {ks}" );
			Console.WriteLine( $"   A={x.ElemsA.Length} B={x.ElemsB.Length} list1=[{string.Join( ",", x.List1.Select( l => l.Name + ":" + l.Slot ) )}] list2=[{string.Join( ",", x.List2.Select( l => l.Name + ":" + l.Slot ) )}]" );
		}
		return 0;
	}

	// Tw3.Tool shader-meta-verify: whole-region consistency checks and statistics
	public static int Verify()
	{
		var c = Load();
		Console.WriteLine( $"entries {c.Entries.Count}, entry area end 0x{c.EntryEnd:X} ({c.EntryEnd}), region {c.Region.Length} bytes" );
		Parse( c );
		long consumed = c.Recs.Sum( x => (long)x.Size );
		Console.WriteLine( $"records parsed {c.Recs.Count}; stop='{c.Stop}'; consumed {consumed} of {c.Region.Length}" );
		var f = c.Footer.AsSpan( 136 ).ToArray();
		Console.WriteLine( $"footer last 64 u32[0..5]: {string.Join( ",", Enumerable.Range( 0, 6 ).Select( i => BinaryPrimitives.ReadUInt32LittleEndian( f.AsSpan( i * 4 ) ) ) )}" );
		int bad = c.Stop == "" && consumed == c.Region.Length ? 0 : 1;
		if ( c.Recs.Count != BinaryPrimitives.ReadUInt32LittleEndian( f.AsSpan( 20 ) ) ) { Console.WriteLine( "PROBLEM record count != footer u32[5]" ); bad++; }
		long missing = 0, refs = 0, badConst = 0;
		var referenced = new HashSet<ulong>();
		foreach ( var x in c.Recs )
		{
			foreach ( var k in x.Keys ) if ( k != 0 ) { refs++; referenced.Add( k ); if ( !c.Entries.ContainsKey( k ) ) missing++; }
			if ( x.PathConst != 0xEF2CA97B9AADAD33UL ) badConst++;
		}
		Console.WriteLine( $"key references {refs}, missing from entry table {missing}, distinct keys referenced {referenced.Count} of {c.Entries.Count} entries; pathConst != EF2CA97B9AADAD33: {badConst}" );
		if ( missing != 0 ) bad++;
		var graphs = c.Recs.GroupBy( x => x.Path ).ToList();
		Console.WriteLine( $"distinct: paths {graphs.Count}, graphId {c.Recs.Select( x => x.GraphId ).Distinct().Count()}, permHash {c.Recs.Select( x => x.PermHash ).Distinct().Count()}, tag {c.Recs.Select( x => x.Tag ).Distinct().Count()}" );
		var stages = StageMap( c, referenced );
		var slotStage = new Dictionary<(int, string), int>();
		foreach ( var x in c.Recs ) for ( int i = 0; i < 9; i++ ) if ( x.Keys[i] != 0 ) { var kk = (i, stages[x.Keys[i]]); slotStage[kk] = slotStage.GetValueOrDefault( kk ) + 1; }
		foreach ( var g in slotStage.OrderBy( x => x.Key.Item1 ) ) Console.WriteLine( $"  slot {g.Key.Item1} stage {g.Key.Item2}: {g.Value}" );
		Console.WriteLine( $"entries never referenced {c.Entries.Keys.Count( k => !referenced.Contains( k ) )}" );
		var per = graphs.Select( g => g.Count() ).OrderBy( x => x ).ToList();
		Console.WriteLine( $"records per graph: min {per[0]} median {per[per.Count / 2]} max {per[^1]}" );
		return bad;
	}

	// Tw3.Tool shader-meta-extract <outDir> <keyhex>...: write each cache entry's DXBC as <keyhex>.dxbc (for dxc -dumpbin)
	public static int Extract( string outDir, string[] keyHex )
	{
		var c = Load();
		Directory.CreateDirectory( outDir );
		using var fs = File.OpenRead( CachePath );
		int bad = 0;
		foreach ( var kh in keyHex )
		{
			ulong k = BinaryPrimitives.ReadUInt64LittleEndian( Convert.FromHexString( kh ) );
			if ( !c.Entries.TryGetValue( k, out var e ) ) { Console.WriteLine( $"{kh}: not in cache" ); bad++; continue; }
			var b = ReadBlob( fs, e );
			if ( b == null ) { Console.WriteLine( $"{kh}: stub/empty" ); bad++; continue; }
			File.WriteAllBytes( System.IO.Path.Combine( outDir, kh + ".dxbc" ), b );
			Console.WriteLine( $"{kh}: {b.Length} bytes {StageOf( b )}" );
		}
		return bad;
	}

	// Signature part ("ISG1"/"OSG1") element semantic names (name + index) of a DXBC blob
	static List<string> Signature( byte[] b, string fourcc )
	{
		var l = new List<string>();
		uint parts = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 28 ) );
		for ( int i = 0; i < parts; i++ )
		{
			int po = (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( 32 + i * 4 ) );
			if ( Encoding.ASCII.GetString( b, po, 4 ) != fourcc ) continue;
			int d = po + 8;
			uint n = BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( d ) );
			for ( int e = 0; e < n; e++ )
			{
				int eo = d + 8 + e * 32;
				int no = d + (int)BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( eo + 4 ) );
				int ne = no; while ( b[ne] != 0 ) ne++;
				l.Add( Encoding.ASCII.GetString( b, no, ne - no ) + BinaryPrimitives.ReadUInt32LittleEndian( b.AsSpan( eo + 8 ) ) );
			}
		}
		return l;
	}

	// Tw3.Tool shader-meta-tags: relate tag bits to the DXIL signatures of the shaders they point at
	public static int Tags()
	{
		var c = Load();
		Parse( c );
		using var fs = File.OpenRead( CachePath );
		var cacheVs = new Dictionary<ulong, HashSet<string>>();
		var cachePs = new Dictionary<ulong, int>();
		HashSet<string> Vs( ulong k ) { if ( !cacheVs.TryGetValue( k, out var s ) ) { var bl = ReadBlob( fs, c.Entries[k] ); cacheVs[k] = s = bl == null ? new() : Signature( bl, "ISG1" ).Select( x => x.TrimEnd( '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' ) ).ToHashSet(); } return s; }
		int Ps( ulong k ) { if ( !cachePs.TryGetValue( k, out var n ) ) { var bl = ReadBlob( fs, c.Entries[k] ); cachePs[k] = n = bl == null ? -1 : Signature( bl, "OSG1" ).Count( x => x.StartsWith( "SV_Target" ) ); } return n; }
		// PS render target count by tag low nibble / low byte
		Console.WriteLine( "PS SV_Target count by tag&0xF:" );
		foreach ( var g in c.Recs.Where( r => r.Keys[1] != 0 ).GroupBy( r => r.Tag & 0xF ).OrderBy( g => g.Key ) )
			Console.WriteLine( $"  0x{g.Key:X}: " + string.Join( ", ", g.GroupBy( r => Ps( r.Keys[1] ) ).OrderBy( x => x.Key ).Select( x => $"{x.Key}RT x{x.Count()}" ) ) );
		// per tag bit: VS input semantics presence when bit set vs clear (restricted to main passes tag&0xF == 5, 1, 5... all with a VS)
		var all = c.Recs.ToList();
		var names = all.SelectMany( r => Vs( r.Keys[0] ) ).Distinct().OrderBy( x => x ).ToList();
		Console.WriteLine( "VS input semantics: " + string.Join( ",", names ) );
		for ( int bit = 4; bit < 20; bit++ )
		{
			var on = all.Where( r => (r.Tag >> bit & 1) != 0 ).ToList(); var off = all.Where( r => (r.Tag >> bit & 1) == 0 ).ToList();
			if ( on.Count == 0 ) continue;
			Console.WriteLine( $"bit {bit} (0x{1 << bit:X}): set {on.Count}, clear {off.Count}" );
			foreach ( var nm in names )
			{
				double a = on.Count( r => Vs( r.Keys[0] ).Contains( nm ) ) / (double)on.Count, bb = off.Count( r => Vs( r.Keys[0] ).Contains( nm ) ) / (double)off.Count;
				if ( Math.Abs( a - bb ) > 0.25 ) Console.WriteLine( $"    {nm}: set {a:P0} clear {bb:P0}" );
			}
		}
		return 0;
	}
}
