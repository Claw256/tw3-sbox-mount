using System.Diagnostics;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline probes for world definitions (.w2w), layers (.w2l), foliage (.flyr), brushes (.vbrush), environments (.env) and SpeedTree (.srt).</summary>
static class WorldProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	static readonly string[] SweepExts = [".w2w", ".w2l", ".flyr", ".vbrush", ".env", ".srt"];

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>Dispatches the world-* commands (single entry point so Program.cs needs one line).</summary>
	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "world-ls": return Ls( args[1], args.Length > 2 ? int.Parse( args[2] ) : 50 );
			case "world-trailer": return Trailer( args[1], int.Parse( args[2] ), args.Length > 3 ? int.Parse( args[3] ) : 256 );
			case "world-strings": return Strings( args[1], int.Parse( args[2] ) );
			case "world-sector": return SectorScan( args[1], int.Parse( args[2] ) );
			case "world-find-sector": return FindSector( args.Length > 1 ? int.Parse( args[1] ) : 20, args.Length > 2 ? args[2] : "", args.Length > 3 ? int.Parse( args[3] ) : 0 );
			case "world-sector-res": return SectorRes( args[1], int.Parse( args[2] ) );
			case "world-sector-sweep": return SectorSweep( args.Length > 1 ? args[1] : "" );
			case "world-sector-dump": return SectorDump( args[1], int.Parse( args[2] ), args.Length > 3 ? int.Parse( args[3] ) : 3 );
			case "world-euler": return EulerTest( args.Length > 1 ? args[1] : "" );
			case "world-info": return Info( args.Length > 1 ? args[1] : "" );
			case "world-find": return Find( args[1], args.Length > 2 ? args[2] : "", args.Length > 3 ? int.Parse( args[3] ) : 5 );
			case "world-blob": return Blob( args[1], int.Parse( args[2] ) );
			case "world-stream-sweep": return StreamSweep( args.Length > 1 ? args[1] : "" );
			case "world-layer-sweep": return LayerSweep( args.Length > 1 ? args[1] : "" );
			case "world-matrix-check": return MatrixCheck( args.Length > 1 ? args[1] : "" );
			case "world-layer": return LayerList( args[1], args.Length > 2 ? int.Parse( args[2] ) : 30 );
			case "world-names": return Names( args[1], args.Length > 2 ? args[2] : "" );
			case "world-flyr-sweep": return FlyrSweep();
			case "world-hash": return HashTest( args.Skip( 1 ).ToArray() );
			case "world-sweep": return Sweep( args.Skip( 1 ).ToArray() );
			default: Console.Error.WriteLine( $"unknown world command {args[0]}" ); return 2;
		}
	}

	// Tw3.Tool world-ls <substring> [max]   - paths (any extension) containing the substring, sorted by path
	public static int Ls( string filter, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var n = 0;
		foreach ( var (path, e) in index.Files.OrderBy( f => f.Key, StringComparer.OrdinalIgnoreCase ) )
		{
			if ( !path.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			Console.WriteLine( $"{e.Size,9}  {path}" );
			if ( ++n >= max ) break;
		}
		return 0;
	}

	// Tw3.Tool world-trailer <path> <chunk> [maxBytes] - hex dump of the bytes after a chunk's property list
	public static int Trailer( string path, int chunk, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var c = f.Chunks[chunk];
		Cr2wReader.ReadChunk( f, c, out var end );
		var left = c.DataOffset + c.DataSize - end;
		Console.WriteLine( $"{c.TypeName} parent={c.ParentId} trailer {left} bytes" );
		for ( var i = 0; i < Math.Min( left, max ); i += 16 )
			Console.WriteLine( $"{i:X4}: " + string.Join( " ", f.Data.Skip( end + i ).Take( Math.Min( 16, left - i ) ).Select( b => $"{b:X2}" ) ) );
		return 0;
	}

	// Tw3.Tool world-strings <path> <chunk> - printable ASCII runs (6+) in a chunk's raw bytes with their offsets
	public static int Strings( string path, int chunk )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var c = f.Chunks[chunk];
		var d = f.Data;
		var i = c.DataOffset;
		var end = c.DataOffset + c.DataSize;
		while ( i < end )
		{
			var j = i;
			while ( j < end && d[j] >= 32 && d[j] < 127 ) j++;
			if ( j - i >= 6 ) Console.WriteLine( $"{i - c.DataOffset:X5}: {System.Text.Encoding.ASCII.GetString( d, i, j - i )}" );
			i = Math.Max( j, i + 1 );
		}

		return 0;
	}

	// Tw3.Tool world-sector <path> <chunk> - scan a CSectorData blob for 3x3 matrices (zero z column/row) and print offsets and spacing
	public static int SectorScan( string path, int chunk )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var c = f.Chunks[chunk];
		var d = f.Data.AsSpan( c.DataOffset, c.DataSize ).ToArray();
		float F( int o ) => BitConverter.ToSingle( d, o );
		var last = -1;
		for ( var o = 0; o + 48 <= d.Length; o++ )
		{
			float m00 = F( o ), m01 = F( o + 4 ), m02 = F( o + 8 ), m10 = F( o + 12 ), m11 = F( o + 16 ), m12 = F( o + 20 ), m20 = F( o + 24 ), m21 = F( o + 28 ), m22 = F( o + 32 );
			if ( m02 != 0 || m12 != 0 || m20 != 0 || m21 != 0 ) continue;
			if ( !(Math.Abs( m00 ) + Math.Abs( m01 ) > 1e-3f) || float.IsNaN( m22 ) || Math.Abs( m22 ) < 1e-3f || Math.Abs( m22 ) > 1000 ) continue;
			Console.WriteLine( $"{o:X5} (+{(last < 0 ? 0 : o - last)}): {m00:F3} {m01:F3} | {m10:F3} {m11:F3} | {m22:F3} | pos {F( o + 36 ):F2} {F( o + 40 ):F2} {F( o + 44 ):F2}" );
			last = o;
		}

		return 0;
	}

	// Tw3.Tool world-find-sector [n] - the n smallest CSectorData chunks among the .w2l files (path, chunk index, size) and the size distribution
	public static int FindSector( int n, string prefix, int minSize )
	{
		using var index = BundleIndex.Open( Bundles );
		var rows = new List<(string path, int chunk, int size, int total)>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			for ( var i = 0; i < f.Chunks.Count; i++ )
				if ( f.Chunks[i].TypeName == "CSectorData" ) rows.Add( (path, i, f.Chunks[i].DataSize, f.Chunks.Count) );
		}

		Console.WriteLine( $"{rows.Count} sector data chunks" );
		foreach ( var r in rows.Where( r => r.size >= minSize ).OrderBy( r => r.size ).Take( n ) ) Console.WriteLine( $"{r.size,9} chunk {r.chunk}/{r.total} {r.path}" );
		return 0;
	}

	static ulong Fnv64( string s, bool a )
	{
		ulong h = 0xCBF29CE484222325;
		foreach ( var ch in s )
		{
			if ( a ) { h ^= (byte)ch; h *= 0x100000001B3; }
			else { h *= 0x100000001B3; h ^= (byte)ch; }
		}

		return h;
	}

	static uint Fnv32( string s, bool a )
	{
		uint h = 0x811C9DC5;
		foreach ( var ch in s )
		{
			if ( a ) { h ^= (byte)ch; h *= 0x01000193; }
			else { h *= 0x01000193; h ^= (byte)ch; }
		}

		return h;
	}

	// Tw3.Tool world-hash <hex...> - look for bundle paths whose FNV hashes (several variants) equal the given hex values
	public static int HashTest( string[] targets )
	{
		var want = targets.Select( t => Convert.ToUInt64( t, 16 ) ).ToHashSet();
		using var index = BundleIndex.Open( Bundles );
		var hits = 0;
		foreach ( var path in index.Files.Keys )
		{
			foreach ( var variant in new[] { path, path.Replace( '/', '\\' ), path.ToLowerInvariant(), path.Replace( '/', '\\' ).ToLowerInvariant(), path.Replace( '\\', '/' ) } )
			{
				for ( var k = 0; k < 4; k++ )
				{
					var h = k switch { 0 => Fnv64( variant, true ), 1 => Fnv64( variant, false ), 2 => Fnv32( variant, true ), _ => Fnv32( variant, false ) };
					if ( want.Contains( h ) ) { Console.WriteLine( $"HIT {h:X} kind {k} on '{variant}'" ); hits++; }
				}
			}
		}

		Console.WriteLine( $"{hits} hits over {index.Files.Count} paths" );
		return 0;
	}

	/// <summary>Path hash (FNV-1a 64 of the lower-case backslash path) to bundle path.</summary>
	static Dictionary<ulong, string> PathHashes( BundleIndex index )
	{
		var map = new Dictionary<ulong, string>( index.Files.Count );
		foreach ( var path in index.Files.Keys )
			map[Fnv64( path.Replace( '/', '\\' ).ToLowerInvariant(), true )] = path;
		return map;
	}

	// Tw3.Tool world-sector-res <path> <chunk> - every 8-byte value in a chunk that equals the path hash of a bundle file, with its offset
	public static int SectorRes( string path, int chunk )
	{
		using var index = BundleIndex.Open( Bundles );
		var map = PathHashes( index );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var c = f.Chunks[chunk];
		var d = f.Data.AsSpan( c.DataOffset, c.DataSize ).ToArray();
		for ( var o = 0; o + 8 <= d.Length; o++ )
			if ( map.TryGetValue( BitConverter.ToUInt64( d, o ), out var p ) ) Console.WriteLine( $"{o:X5} ({o}): {p}" );
		return 0;
	}

	// Tw3.Tool world-sector-sweep [prefix] - parse every CSectorData; tally failures, object types, data sizes per type, resource hash resolution
	public static int SectorSweep( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var map = PathHashes( index );
		int files = 0, ok = 0, bad = 0, resources = 0, resolved = 0, nullFirst = 0, nonNullFirst = 0;
		var failures = new Dictionary<string, int>();
		var types = new Dictionary<string, int>();
		var sizes = new Dictionary<string, int>();
		var unresolved = new Dictionary<ulong, int>();
		var firstPath = new Dictionary<byte, string>();
		double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9, minZ = 1e9, maxZ = -1e9;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			foreach ( var c in f.Chunks.Where( c => c.TypeName == "CSectorData" ) )
			{
				files++;
				try
				{
					var s = SectorData.Parse( f, c );
					ok++;
					if ( s.Resources.Count > 0 && s.Resources[0].Hash == 0 ) nullFirst++; else nonNullFirst++;
					foreach ( var r in s.Resources.Skip( 1 ) )
					{
						resources++;
						if ( map.ContainsKey( r.Hash ) ) resolved++; else unresolved[r.Hash] = unresolved.GetValueOrDefault( r.Hash ) + 1;
					}

					for ( var i = 0; i < s.Objects.Count; i++ )
					{
						var o = s.Objects[i];
						Bump( types, $"type {o.Type}" );
						if ( o.Type is 1 or 2 or 3 or 7 or 10 or 5 or 6 or 4 )
						{
							var idx = BitConverter.ToUInt16( o.Data, 56 );
							if ( idx >= 1 && idx < s.Resources.Count )
							{
								Bump( types, $"  type {o.Type} resource ext {Path.GetExtension( map[s.Resources[idx].Hash] )}" );
								float tx = BitConverter.ToSingle( o.Data, 36 ), ty = BitConverter.ToSingle( o.Data, 40 ), tz = BitConverter.ToSingle( o.Data, 44 );
								minX = Math.Min( minX, tx ); maxX = Math.Max( maxX, tx ); minY = Math.Min( minY, ty ); maxY = Math.Max( maxY, ty ); minZ = Math.Min( minZ, tz ); maxZ = Math.Max( maxZ, tz );
							}

							if ( idx >= 1 && idx < s.Resources.Count )
							{
								Bump( types, $"  type {o.Type} resource index in range" );
								var r = s.Resources[(int)idx];
								float Fl( int k ) => BitConverter.ToSingle( o.Data, k );
								float cx = (r.MinX + r.MaxX) / 2, cy = (r.MinY + r.MaxY) / 2, cz = (r.MinZ + r.MaxZ) / 2;
								// row-vector convention: world = local * M + t; column convention: world = M * local + t
								double rx = cx * Fl( 0 ) + cy * Fl( 12 ) + cz * Fl( 24 ) + Fl( 36 ), ry = cx * Fl( 4 ) + cy * Fl( 16 ) + cz * Fl( 28 ) + Fl( 40 ), rz = cx * Fl( 8 ) + cy * Fl( 20 ) + cz * Fl( 32 ) + Fl( 44 );
								double qx = cx * Fl( 0 ) + cy * Fl( 4 ) + cz * Fl( 8 ) + Fl( 36 ), qy = cx * Fl( 12 ) + cy * Fl( 16 ) + cz * Fl( 20 ) + Fl( 40 ), qz = cx * Fl( 24 ) + cy * Fl( 28 ) + cz * Fl( 32 ) + Fl( 44 );
								var eRow = Math.Abs( rx - o.X ) + Math.Abs( ry - o.Y ) + Math.Abs( rz - o.Z );
								var eCol = Math.Abs( qx - o.X ) + Math.Abs( qy - o.Y ) + Math.Abs( qz - o.Z );
								Bump( types, $"  type {o.Type} flags@50={BitConverter.ToUInt16( o.Data, 50 ):X4} {(eRow < 0.05 ? "match" : "NOMATCH")}" );
								if ( eRow < 0.05 ) Bump( types, $"  type {o.Type} row pos == transformed bbox centre, row-vector convention" );
								if ( eCol < 0.05 ) Bump( types, $"  type {o.Type} row pos == transformed bbox centre, column convention" );
							}
							else
							{
								Bump( types, $"  type {o.Type} resource index OUT of range" );
								if ( types[$"  type {o.Type} resource index OUT of range"] <= 6 )
									Console.WriteLine( $"OUT {path} #{i} R={s.Resources.Count} param {o.Param}: " + string.Join( " ", o.Data.Skip( 44 ).Select( b => $"{b:X2}" ) ) );
							}
						}

						if ( !firstPath.ContainsKey( o.Type ) ) firstPath[o.Type] = $"{path} chunk {Array.IndexOf( f.Chunks.ToArray(), c )} #{i}";
						Bump( sizes, $"type {o.Type} size {o.Data.Length}" );
					}
				}
				catch ( Exception ex )
				{
					bad++;
					Bump( failures, ex.Message.Length > 70 ? ex.Message[..70] : ex.Message );
					if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" );
				}
			}
		}

		Console.WriteLine( $"sector chunks {files}: ok {ok}, failed {bad}; resource record 0 is null in {nullFirst}, not null in {nonNullFirst}" );
		Console.WriteLine( $"resource records (excluding record 0) {resources}, hash found in bundles {resolved}, unresolved distinct {unresolved.Count}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"  fail {n,6}  {k}" );
		foreach ( var (k, n) in types.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {n,9}  {k}" );
		Console.WriteLine( $"translation extent of mesh-like objects: x {minX:F1}..{maxX:F1}  y {minY:F1}..{maxY:F1}  z {minZ:F1}..{maxZ:F1}" );
		foreach ( var (k, p) in firstPath.OrderBy( x => x.Key ) ) Console.WriteLine( $"  first of type {k}: {p}" );
		foreach ( var (k, n) in sizes.OrderByDescending( x => x.Value ).Take( 60 ) ) Console.WriteLine( $"  {n,9}  {k}" );
		return 0;
	}

	// Tw3.Tool world-sector-dump <path> <chunk> [perType] - the first few objects of each type, row fields and data hex
	public static int SectorDump( string path, int chunk, int per )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var s = SectorData.Parse( f, f.Chunks[chunk] );
		Console.WriteLine( $"version {s.Version}, {s.Resources.Count} resources, {s.Objects.Count} objects" );
		var shown = new Dictionary<int, int>();
		for ( var i = 0; i < s.Objects.Count; i++ )
		{
			var o = s.Objects[i];
			if ( shown.GetValueOrDefault( o.Type ) >= per ) continue;
			shown[o.Type] = shown.GetValueOrDefault( o.Type ) + 1;
			Console.WriteLine( $"#{i} type {o.Type} flags {o.Flags} param {o.Param} off {o.DataOffset} extra {o.Extra} pos {o.X:F2} {o.Y:F2} {o.Z:F2}  len {o.Data.Length}" );
			for ( var k = 0; k < o.Data.Length; k += 16 )
				Console.WriteLine( $"      {k,3}: " + string.Join( " ", o.Data.Skip( k ).Take( 16 ).Select( b => $"{b:X2}" ) ) );
		}

		return 0;
	}

	static double[] RotX( double a ) { var c = Math.Cos( a ); var s = Math.Sin( a ); return [1, 0, 0, 0, c, s, 0, -s, c]; }
	static double[] RotY( double a ) { var c = Math.Cos( a ); var s = Math.Sin( a ); return [c, 0, -s, 0, 1, 0, s, 0, c]; }
	static double[] RotZ( double a ) { var c = Math.Cos( a ); var s = Math.Sin( a ); return [c, s, 0, -s, c, 0, 0, 0, 1]; }
	static double[] Mul( double[] a, double[] b )
	{
		var r = new double[9];
		for ( var i = 0; i < 3; i++ )
			for ( var j = 0; j < 3; j++ )
				r[i * 3 + j] = a[i * 3] * b[j] + a[i * 3 + 1] * b[3 + j] + a[i * 3 + 2] * b[6 + j];
		return r;
	}

	// Tw3.Tool world-euler [prefix] - find the Euler convention: entities with non-zero rotation[0]/[1] whose position coincides with a sector mesh object
	public static int EulerTest( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var samples = new List<(float[] rot, double[] m)>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			var si = Array.FindIndex( f.Chunks.ToArray(), c => c.TypeName == "CSectorData" );
			if ( si < 0 ) continue;
			SectorData s;
			try { s = SectorData.Parse( f, f.Chunks[si] ); } catch { continue; }
			foreach ( var c in f.Chunks )
			{
				if ( c.TypeName == "CLayer" || c.TypeName == "CSectorData" ) continue;
				Cr2wStruct tree;
				try { tree = Cr2wReader.ReadChunk( f, c, out _ ); } catch { continue; }
				if ( tree.Get<Cr2wStruct>( "transform" ) is not { } tr || tr.Get<Cr2wArray>( "rotation" ) is not { } rot || tr.Get<Cr2wArray>( "translation" ) is not { } tl ) continue;
				var r = rot.Items.Select( v => (float)((Cr2wScalar)v).Real ).ToArray();
				if ( Math.Abs( r[0] ) < 1 && Math.Abs( r[1] ) < 1 ) continue;
				var t = tl.Items.Select( v => (float)((Cr2wScalar)v).Real ).ToArray();
				foreach ( var o in s.Objects.Where( o => o.Type == 1 || o.Type == 2 ) )
				{
					var d = o.Data;
					if ( Math.Abs( BitConverter.ToSingle( d, 36 ) - t[0] ) > 1e-3 || Math.Abs( BitConverter.ToSingle( d, 40 ) - t[1] ) > 1e-3 || Math.Abs( BitConverter.ToSingle( d, 44 ) - t[2] ) > 1e-3 ) continue;
					var m = new double[9];
					for ( var k = 0; k < 9; k++ ) m[k] = BitConverter.ToSingle( d, k * 4 );
					for ( var row = 0; row < 3; row++ )
					{
						var len = Math.Sqrt( m[row * 3] * m[row * 3] + m[row * 3 + 1] * m[row * 3 + 1] + m[row * 3 + 2] * m[row * 3 + 2] );
						for ( var k = 0; k < 3; k++ ) m[row * 3 + k] /= len;
					}

					samples.Add( (r, m) );
					break;
				}
			}
		}

		Console.WriteLine( $"{samples.Count} entity/object pairs with rotation[0] or [1] non-zero" );
		var results = new List<(string name, int hits)>();
		var axes = new Func<double, double[]>[] { RotX, RotY, RotZ };
		foreach ( var perm in new[] { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } } )
		{
			// perm[i] = which entity rotation slot is applied as the i-th matrix factor; axis of slot k chosen from an assignment of {X,Y,Z}.
			foreach ( var axisAssign in new[] { new[] { 0, 1, 2 }, new[] { 1, 0, 2 }, new[] { 2, 1, 0 }, new[] { 0, 2, 1 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 } } )
				for ( var signs = 0; signs < 8; signs++ )
				{
					var hits = 0;
					foreach ( var (r, m) in samples )
					{
						double[]? acc = null;
						foreach ( var slot in perm )
						{
							var ang = r[slot] * Math.PI / 180 * ((signs >> slot & 1) != 0 ? -1 : 1);
							var f = axes[axisAssign[slot]]( ang );
							acc = acc is null ? f : Mul( acc, f );
						}

						var err = 0.0;
						for ( var k = 0; k < 9; k++ ) err = Math.Max( err, Math.Abs( acc![k] - m[k] ) );
						if ( err < 0.02 ) hits++;
					}

					results.Add( ($"factor order {string.Join( "", perm )} slot->axis [{string.Join( ",", axisAssign.Select( a => "XYZ"[a] ) )}] signs {Convert.ToString( signs, 2 ).PadLeft( 3, '0' )}", hits) );
				}
		}

		foreach ( var (name, hits) in results.OrderByDescending( r => r.hits ).Take( 8 ) ) Console.WriteLine( $"{hits,5}  {name}" );
		return 0;
	}

	// Tw3.Tool world-info [w2w path] - decode world definitions (all ten when no path) and print terrain, environment, layer tree and cross-checks
	public static int Info( string only )
	{
		using var index = BundleIndex.Open( Bundles );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) && f.Key.Contains( only, StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Key ) )
		{
			W2World w;
			try { w = W2World.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { Console.WriteLine( $"=== {path}: PARSE FAILED {ex.GetType().Name}: {ex.Message}" ); continue; }
			var t = w.Terrain;
			Console.WriteLine( $"=== {path}: {w.ChunkCount} chunks, {w.LayerGroupCount} groups, {w.LayerInfoCount} layers" );
			Console.WriteLine( $"  terrain: size {t.TerrainSize} m, corner ({t.CornerX}, {t.CornerY}, {t.CornerZ}), tiles {t.NumTilesPerEdge}x{t.NumTilesPerEdge} of {t.TileSize} m, tileRes {t.TileRes}, clipmap {t.ClipmapSize} (= {t.MetresPerHeightTexel:F4} m/texel), clipSize {t.ClipSize}, stack {t.NumClipmapStackLevels}, elevation {t.LowestElevation}..{t.HighestElevation}" );
			var tilesOk = t.TilePaths.Count( p => p.Length > 0 && index.TryGet( p, out _ ) );
			Console.WriteLine( $"  tiles listed {t.TilePaths.Count}, present in bundles {tilesOk}; heightRanges {t.TileHeightRanges.Count} (min {(t.TileHeightRanges.Count > 0 ? t.TileHeightRanges.Min( r => r.Min ) : 0):F1}, max {(t.TileHeightRanges.Count > 0 ? t.TileHeightRanges.Max( r => r.Max ) : 0):F1}), waterHeights {t.MinWaterHeight.Count} (non-zero {t.MinWaterHeight.Count( x => x != 0 )}), textureParams {t.TextureParams.Count}, grassBrushes {t.GrassBrushes.Count( b => b is not null )}/{t.GrassBrushes.Count}, material {t.Material}" );
			var firstTile = t.TilePaths.FirstOrDefault() ?? "";
			var lastTile = t.TilePaths.LastOrDefault() ?? "";
			Console.WriteLine( $"  first tile {firstTile}, last tile {lastTile}" );
			var e = w.Environment;
			Console.WriteLine( $"  environment: env {e.EnvironmentDefinition}; scenes env {e.ScenesEnvironmentDefinition}; weather {e.WeatherTemplate}; sunYaw {e.SunYawDegrees} shift {e.SunCurveShiftFactor}; waterShadersDisabled {e.DisableWaterShaders}; cascades {e.NumShadowCascades}, terrain shadow dist {e.TerrainShadowsDistance}" );
			Console.WriteLine( $"  sky: mesh {e.SkyboxMesh}, sun {e.SunMesh}, moon {e.MoonMesh}, skyMat {e.SkyboxMaterial}, wind dampers {e.LocalWindDampers}" );
			Console.WriteLine( $"  foliage: grassmask {w.GrassMaskPath}, {w.GrassMasks.Count} grass occurrence masks ({string.Join( ", ", w.GrassMasks.Take( 4 ).Select( m => $"{m.SrtFileName} {m.LastCol - m.FirstCol + 1}x{m.LastRow - m.FirstRow + 1} @{m.CellSize}m" ) )}), vegetation brushes {w.VegetationBrushes.Count}" );
			Console.WriteLine( $"  occlusion tiles {w.OcclusionTiles.Count}, soundbanks [{string.Join( ", ", w.SoundBanks )}], playgo [{string.Join( ", ", w.PlayGoChunks )}], explorations {w.CookedExplorations}, waypoints {w.CookedWaypoints}, hidden groups csv {w.InitiallyHiddenGroups}" );

			var layers = w.AllLayers().ToList();
			var present = layers.Count( l => index.TryGet( l.Layer.DepotPath, out _ ) );
			Console.WriteLine( $"  layers {layers.Count} (listed {w.LayerInfoCount}), present as .w2l in bundles {present}; top-level groups {w.Root.Groups.Count}; max depth {Depth( w.Root )}" );
			var tags = layers.GroupBy( l => l.Layer.BuildTag ).Select( g => $"{g.Key} {g.Count()}" );
			Console.WriteLine( $"  build tags: {string.Join( ", ", tags )}" );
			var folder = Path.GetDirectoryName( path )!.Replace( '\\', '/' ) + "/";
			var listed = layers.Select( l => BundleIndex.NormalizePath( l.Layer.DepotPath ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			var onDisk = index.Files.Keys.Where( k => k.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) && k.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) ).ToList();
			Console.WriteLine( $"  .w2l under {folder}: {onDisk.Count}, not listed in the world: {onDisk.Count( k => !listed.Contains( k ) )}; listed but missing: {layers.Count( l => !index.TryGet( l.Layer.DepotPath, out _ ) )}" );
			if ( w.InitiallyHiddenGroups is { } csv && index.TryGet( csv, out var ce ) )
			{
				var lines = System.Text.Encoding.Latin1.GetString( ce.Bundle.Read( ce ) ).Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Skip( 1 ).ToList();
				var groupPaths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
				void Walk( W2LayerGroup g ) { groupPaths.Add( "world" + (g.Parent is null ? "" : "\\" + g.Path) ); foreach ( var c in g.Groups ) Walk( c ); }
				Walk( w.Root );
				Console.WriteLine( $"  initially hidden groups: {lines.Count}, found in the tree {lines.Count( groupPaths.Contains )}" );
				if ( only.Length > 0 ) foreach ( var l in lines.Where( l => !groupPaths.Contains( l ) ).Take( 8 ) ) Console.WriteLine( $"    not in tree: {l}" );
			}
		}

		return 0;
	}

	// Tw3.Tool world-find <chunkType> [pathPrefix] [n] - first n .w2l files that contain a chunk of that type (path and chunk index)
	public static int Find( string type, string prefix, int n )
	{
		using var index = BundleIndex.Open( Bundles );
		var shown = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Value.Size ) )
		{
			var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			var i = Array.FindIndex( f.Chunks.ToArray(), c => c.TypeName == type );
			if ( i < 0 ) continue;
			Console.WriteLine( $"{entry.Size,9} chunk {i}/{f.Chunks.Count} {path}" );
			if ( ++shown >= n ) break;
		}

		return 0;
	}

	// Tw3.Tool world-blob <path> <chunk> - the SharedDataBuffer properties of a chunk: length, whether it is CR2W, first bytes
	public static int Blob( string path, int chunk )
	{
		using var index = BundleIndex.Open( Bundles );
		var f = Cr2wFile.Parse( index.Read( path ) );
		var tree = Cr2wReader.ReadChunk( f, f.Chunks[chunk], out _ );
		foreach ( var fld in tree.Fields.Where( x => x.Value is Cr2wBlob ) )
		{
			var b = ((Cr2wBlob)fld.Value).Bytes;
			Console.WriteLine( $"{fld.Name}: {b.Length} bytes, CR2W {Cr2wFile.IsCr2w( b )}" );
			for ( var k = 0; k < Math.Min( b.Length, 160 ); k += 16 )
				Console.WriteLine( $"  {k:X3}: " + string.Join( " ", b.Skip( k ).Take( 16 ).Select( x => $"{x:X2}" ) ) );
			if ( Cr2wFile.IsCr2w( b ) )
			{
				var e = Cr2wFile.Parse( b );
				Console.WriteLine( $"  embedded: {e.Chunks.Count} chunks: " + string.Join( ", ", e.Chunks.Select( c => c.TypeName ).Take( 12 ) ) );
				foreach ( var im in e.Imports ) Console.WriteLine( $"    import {im.ClassName} {im.Path}" );
				foreach ( var c in e.Chunks )
				{
					Console.WriteLine( $"    chunk {c.TypeName} parent {c.ParentId} size {c.DataSize}" );
					try
					{
						var t = Cr2wReader.ReadChunk( e, c, out var end );
						foreach ( var ff in t.Fields )
							Console.WriteLine( $"      {ff.Name} : {ff.TypeName} = {(ff.Value is Cr2wScalar sc ? sc.Text ?? (sc.Real != 0 && sc.Integer == 0 ? sc.Real.ToString( "G7" ) : sc.Integer.ToString()) : ff.Value is Cr2wArray ar && ar.Items.All( x => x is Cr2wScalar ) ? "[" + string.Join( ", ", ar.Items.Take( 6 ).Select( x => ((Cr2wScalar)x).Real.ToString( "G7" ) ) ) + "]" : ff.Value.GetType().Name)}" );
						Console.WriteLine( $"      trailer {c.DataOffset + c.DataSize - end} bytes" );
					}
					catch ( Exception ex ) { Console.WriteLine( "      ERR " + ex.Message ); }
				}
			}
		}

		return 0;
	}

	// Tw3.Tool world-stream-sweep [prefix] - tally the chunk types inside the entities' streamingDataBuffer blobs (embedded CR2W)
	public static int StreamSweep( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		int blobs = 0, empty = 0, cr2w = 0, notCr2w = 0, parseFail = 0;
		var types = new Dictionary<string, int>();
		var firstSeen = new Dictionary<string, string>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
			foreach ( var c in f.Chunks )
			{
				if ( c.TypeName == "CLayer" || c.TypeName == "CSectorData" ) continue;
				Cr2wStruct tree;
				try { tree = Cr2wReader.ReadChunk( f, c, out _ ); } catch { continue; }
				foreach ( var fld in tree.Fields )
				{
					if ( fld.Value is not Cr2wBlob blob ) continue;
					blobs++;
					if ( blob.Bytes.Length == 0 ) { empty++; continue; }
					if ( !Cr2wFile.IsCr2w( blob.Bytes ) ) { notCr2w++; continue; }
					try
					{
						var e = Cr2wFile.Parse( blob.Bytes );
						cr2w++;
						foreach ( var ec in e.Chunks ) { Bump( types, ec.TypeName ); if ( !firstSeen.ContainsKey( ec.TypeName ) ) firstSeen[ec.TypeName] = $"{path} chunk {Array.IndexOf( f.Chunks.ToArray(), c )}"; }
					}
					catch { parseFail++; }
				}
			}
		}

		Console.WriteLine( $"blobs {blobs}: empty {empty}, CR2W {cr2w}, not CR2W {notCr2w}, CR2W parse failures {parseFail}" );
		foreach ( var (k, n) in types.OrderByDescending( x => x.Value ).Take( 40 ) ) Console.WriteLine( $"  {n,8}  {k}   e.g. {firstSeen[k]}" );
		return 0;
	}

	// Tw3.Tool world-layer-sweep [prefix] - decode every .w2l with W2Layer and check: parse failures, entity trailers vs child chunks, template and mesh paths in the bundles,
	// sector resources, and per world (via the world's layer list) how many placements lie inside the terrain rectangle
	public static int LayerSweep( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		var map = PathHashes( index );

		// layer path -> world terrain rectangle
		var owner = new Dictionary<string, (string world, W2WorldTerrain t)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (wp, we) in index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var w = W2World.Parse( we.Bundle.Read( we ) );
			foreach ( var (_, l) in w.AllLayers() ) owner[BundleIndex.NormalizePath( l.DepotPath )] = (wp, w.Terrain);
		}

		int files = 0, bad = 0, entities = 0, withTemplate = 0, templateOk = 0, trailerMismatch = 0, comps = 0, meshComps = 0, meshOk = 0, embeddedMeshComps = 0;
		long sectorObjects = 0, sectorMeshObjects = 0, resourcesOk = 0, resources = 0;
		var failures = new Dictionary<string, int>();
		var compTypes = new Dictionary<string, int>();
		var entityTypes = new Dictionary<string, int>();
		var perWorld = new Dictionary<string, long[]>();
		var entityTrailer = new Dictionary<string, int>();
		var templateMissing = new Dictionary<string, int>();
		var outExamples = new List<string>();
		var distinctTemplates = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var distinctMeshes = new HashSet<ulong>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			W2Layer l;
			try { l = W2Layer.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; if ( !failures.ContainsKey( "folder " + Path.GetDirectoryName( path )!.Replace( '\\', '/' ) ) ) Console.WriteLine( $"  FIRSTFAIL {path} {entry.Size}" ); Bump( failures, "folder " + Path.GetDirectoryName( path )!.Replace( '\\', '/' ) ); Bump( failures, ex.GetType().Name + ": " + (ex.Message.Length > 70 ? ex.Message[..70] : ex.Message) ); if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex}" ); continue; }

			var wkey = owner.TryGetValue( path, out var ow ) ? ow.world : "(unlisted in any world)";
			if ( !perWorld.TryGetValue( wkey, out var pw ) ) perWorld[wkey] = pw = new long[6];
			bool In( double x, double y )
			{
				if ( !owner.TryGetValue( path, out var o2 ) ) return true;
				var t = o2.t;
				return x >= t.CornerX && x <= t.CornerX + t.TerrainSize && y >= t.CornerY && y <= t.CornerY + t.TerrainSize;
			}

			foreach ( var e in l.Entities )
			{
				entities++;
				pw[0]++;
				Bump( entityTypes, e.TypeName );
				if ( In( e.Transform.X, e.Transform.Y ) ) pw[1]++;
				else if ( outExamples.Count < 6 ) outExamples.Add( $"entity {e.TypeName} {e.Transform.X:F0},{e.Transform.Y:F0},{e.Transform.Z:F0} in {path}" );
				if ( e.Template is not null )
				{
					withTemplate++;
					distinctTemplates.Add( e.Template );
					if ( index.TryGet( e.Template, out _ ) ) templateOk++; else Bump( templateMissing, e.Template );
				}

				var childChunks = e.Components.Count( c => !c.Embedded );
				Bump( entityTrailer, e.TrailerMatches ? "trailer matches children" : (childChunks == 0 ? "no children, trailer unparsed" : "HAS children, trailer unparsed: " + e.TypeName) );
				if ( false ) { trailerMismatch++; if ( outExamples.Count < 30 ) outExamples.Add( $"trailer {e.TrailerComponentIds.Count} ids vs {childChunks} children: {e.TypeName} chunk {e.ChunkIndex} in {path}" ); }
				foreach ( var c in e.Components )
				{
					comps++;
					Bump( compTypes, c.TypeName + (c.Embedded ? " (embedded)" : "") );
					if ( c.Mesh is not null )
					{
						meshComps++;
						if ( c.Embedded ) embeddedMeshComps++;
						if ( index.TryGet( c.Mesh, out _ ) ) meshOk++;
					}
				}
			}

			if ( l.Sector is { } s )
			{
				resources += s.Resources.Count - 1;
				foreach ( var r in s.Resources.Skip( 1 ) ) { if ( map.ContainsKey( r.Hash ) ) resourcesOk++; distinctMeshes.Add( r.Hash ); }
				foreach ( var o in s.Objects )
				{
					sectorObjects++;
					if ( !o.HasTransform ) continue;
					sectorMeshObjects++;
					pw[2]++;
					var (x, y, _) = o.Translation;
					if ( In( x, y ) ) pw[3]++;
					else if ( outExamples.Count < 12 ) outExamples.Add( $"sector type {o.Type} {x:F0},{y:F0} in {path}" );
				}
			}
		}

		Console.WriteLine( $"layers {files}: parsed {files - bad}, failed {bad}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"  fail {n,6}  {k}" );
		Console.WriteLine( $"entities {entities}; with template {withTemplate} (distinct {distinctTemplates.Count}), template present in bundles {templateOk}; entities whose trailer component count != child chunk count {trailerMismatch}" );
		foreach ( var (k, n) in templateMissing.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  missing template {n}x {k}" );
		Console.WriteLine( $"components {comps}; with a mesh handle {meshComps} (of which embedded {embeddedMeshComps}), mesh present {meshOk}" );
		Console.WriteLine( $"sector objects {sectorObjects} (with transform {sectorMeshObjects}); sector resources {resources} (distinct {distinctMeshes.Count}), hash found in bundles {resourcesOk}" );
		foreach ( var (k, n) in entityTrailer.OrderByDescending( x => x.Value ).Take( 12 ) ) Console.WriteLine( $"  entity trailer: {n,8}  {k}" );
		Console.WriteLine( "entity types:" );
		foreach ( var (k, n) in entityTypes.OrderByDescending( x => x.Value ).Take( 25 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "component types:" );
		foreach ( var (k, n) in compTypes.OrderByDescending( x => x.Value ).Take( 40 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "per world (entities / in terrain rect, sector objects with transform / in rect):" );
		foreach ( var (k, v) in perWorld.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {k}: {v[0]} / {v[1]}, {v[2]} / {v[3]}" );
		foreach ( var s in outExamples ) Console.WriteLine( "  outside: " + s );
		return 0;
	}

	// Tw3.Tool world-flyr-sweep - decode every .flyr (W2FoliageCell) and every .vbrush (W2VegetationBrush); check bounds, imports, name vs cell rectangle, totals per world folder
	public static int FlyrSweep()
	{
		using var index = BundleIndex.Open( Bundles );
		int files = 0, bad = 0, instances = 0, outsideBbox = 0, outsideCell = 0, nameMismatch = 0, treeTypes = 0, treesPresent = 0;
		var versions = new Dictionary<string, int>();
		var perFolder = new Dictionary<string, (int cells, long inst)>();
		var failures = new Dictionary<string, int>();
		var treeUse = new Dictionary<string, int>();
		float minScale = 1e9f, maxScale = -1e9f, maxLenErr = 0, minZ = 1e9f, maxZ = -1e9f;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".flyr", StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			W2FoliageCell cell;
			try { cell = W2FoliageCell.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; if ( !failures.ContainsKey( "folder " + Path.GetDirectoryName( path )!.Replace( '\\', '/' ) ) ) Console.WriteLine( $"  FIRSTFAIL {path} {entry.Size}" ); Bump( failures, "folder " + Path.GetDirectoryName( path )!.Replace( '\\', '/' ) ); Bump( failures, ex.Message.Length > 70 ? ex.Message[..70] : ex.Message ); if ( bad <= 3 || (path.StartsWith( "levels/prolog_village/" ) && failures.Values.Sum() < 40) ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			Bump( versions, $"version {cell.Version}" );
			var m = System.Text.RegularExpressions.Regex.Match( Path.GetFileName( path ), @"foliage_(-?[\d.]+)_(-?[\d.]+)\.flyr" );
			if ( !m.Success || Math.Abs( double.Parse( m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture ) - cell.CellMin.X ) > 0.01 || Math.Abs( double.Parse( m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture ) - cell.CellMin.Y ) > 0.01 ) nameMismatch++;
			var folder = Path.GetDirectoryName( path )!.Replace( '\\', '/' );
			var pf = perFolder.GetValueOrDefault( folder );
			perFolder[folder] = (pf.cells + 1, pf.inst + cell.InstanceCount);
			foreach ( var (tree, list, isGrass) in cell.Trees.Select( t => (t.Tree, t.Instances, false) ).Concat( cell.Grass.Select( t => (t.Tree, t.Instances, true) ) ) )
			{
				treeTypes++;
				if ( index.TryGet( tree, out _ ) ) treesPresent++;
				Bump( treeUse, tree, list.Count );
				foreach ( var i in list )
				{
					instances++;
					if ( !isGrass && (i.X < cell.BoundsMin.X - 0.01f || i.X > cell.BoundsMax.X + 0.01f || i.Y < cell.BoundsMin.Y - 0.01f || i.Y > cell.BoundsMax.Y + 0.01f || i.Z < cell.BoundsMin.Z - 0.01f || i.Z > cell.BoundsMax.Z + 0.01f) ) outsideBbox++;
					if ( i.X < cell.CellMin.X - 0.01f || i.X > cell.CellMax.X + 0.01f || i.Y < cell.CellMin.Y - 0.01f || i.Y > cell.CellMax.Y + 0.01f ) outsideCell++;
					minScale = Math.Min( minScale, i.Scale ); maxScale = Math.Max( maxScale, i.Scale );
					minZ = Math.Min( minZ, i.Z ); maxZ = Math.Max( maxZ, i.Z );
					maxLenErr = Math.Max( maxLenErr, Math.Abs( i.CosYaw * i.CosYaw + i.SinYaw * i.SinYaw - 1 ) );
				}
			}
		}

		Console.WriteLine( $".flyr {files}: parsed {files - bad}, failed {bad}; cells whose file name disagrees with gridbbox {nameMismatch}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  fail {n}  {k}" );
		foreach ( var (k, n) in versions ) Console.WriteLine( $"  {k}: {n}" );
		Console.WriteLine( $"instances {instances}; outside the file's bbox {outsideBbox}; outside the cell rectangle {outsideCell}; tree type records {treeTypes} (resource present {treesPresent}), distinct trees {treeUse.Count}" );
		Console.WriteLine( $"scale {minScale:F2}..{maxScale:F2}; max | cos^2 + sin^2 - 1 | {maxLenErr:E2}; z {minZ:F1}..{maxZ:F1}" );
		foreach ( var (k, v) in perFolder.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {k}: {v.cells} cells, {v.inst} instances" );
		foreach ( var (k, n) in treeUse.OrderByDescending( x => x.Value ).Take( 8 ) ) Console.WriteLine( $"  most used: {n,8}  {k}" );

		int brushes = 0, entries = 0, badBrush = 0, entriesOk = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".vbrush", StringComparison.OrdinalIgnoreCase ) ) )
		{
			brushes++;
			try
			{
				var b = W2VegetationBrush.Parse( entry.Bundle.Read( entry ) );
				entries += b.Entries.Count;
				entriesOk += b.Entries.Count( e => index.TryGet( e.Resource, out _ ) );
			}
			catch ( Exception ex ) { badBrush++; Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); }
		}

		Console.WriteLine( $".vbrush {brushes}: failed {badBrush}; entries {entries}, resource present in bundles {entriesOk}" );
		return 0;
	}

	// Tw3.Tool world-names <path> [substring] - the name table of a file (index, text), optionally filtered
	public static int Names( string path, string filter )
	{
		using var index = BundleIndex.Open( Bundles );
		var raw = index.Read( path );
		var f = Cr2wFile.Parse( raw );
		var tableOffset = (int)BitConverter.ToUInt32( raw, 0x28 + 12 );
		var stringsOffset = (int)BitConverter.ToUInt32( raw, 0x28 );
		for ( var i = 0; i < f.Names.Count; i++ )
		{
			if ( filter.Length != 0 && !f.Names[i].Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
			var off = BitConverter.ToUInt32( raw, tableOffset + i * 8 );
			var hash = BitConverter.ToUInt32( raw, tableOffset + i * 8 + 4 );
			Console.WriteLine( $"{i,4}: {f.Names[i],-30} strOffset {off,6} stored hash {hash:X8} fnv32(text) {Fnv32( f.Names[i], true ):X8} {(Fnv32( f.Names[i], true ) == hash ? "" : "<-- differs")}" );
		}
		return 0;
	}

	// Tw3.Tool world-matrix-check [prefix] - compare RedTransform.ToMatrix() of every entity with the sector object (type 1 or 2) at the same position: how many agree, and how many of the scaled ones
	public static int MatrixCheck( string prefix )
	{
		using var index = BundleIndex.Open( Bundles );
		int pairs = 0, agree = 0, scaledPairs = 0, scaledAgree = 0, nonUniform = 0, nonUniformAgree = 0;
		var worst = new List<string>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2l", StringComparison.OrdinalIgnoreCase ) && f.Key.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var l = W2Layer.Parse( entry.Bundle.Read( entry ) );
			if ( l.Sector is not { } s ) continue;
			var byPos = new Dictionary<(int, int, int), SectorObject>();
			foreach ( var o in s.Objects.Where( o => o.Type is 1 or 2 ) )
			{
				var (x, y, z) = o.Translation;
				byPos.TryAdd( ((int)MathF.Round( x * 100 ), (int)MathF.Round( y * 100 ), (int)MathF.Round( z * 100 )), o );
			}

			foreach ( var e in l.Entities )
			{
				if ( !byPos.TryGetValue( ((int)MathF.Round( e.Transform.X * 100 ), (int)MathF.Round( e.Transform.Y * 100 ), (int)MathF.Round( e.Transform.Z * 100 )), out var o ) ) continue;
				pairs++;
				var m = e.Transform.ToMatrix();
				var sm = o.Matrix3();
				var err = 0f;
				for ( var k = 0; k < 9; k++ ) err = Math.Max( err, Math.Abs( m[k] - sm[k] ) );
				var ok = err < 2e-3f;
				if ( ok ) agree++;
				var t = e.Transform;
				var scaled = Math.Abs( t.ScaleX - 1 ) > 1e-3 || Math.Abs( t.ScaleY - 1 ) > 1e-3 || Math.Abs( t.ScaleZ - 1 ) > 1e-3;
				if ( scaled ) { scaledPairs++; if ( ok ) scaledAgree++; else if ( worst.Count < 5 ) worst.Add( $"{path} chunk {e.ChunkIndex} scale {t.ScaleX},{t.ScaleY},{t.ScaleZ} err {err:F3}" ); }
				if ( scaled && (Math.Abs( t.ScaleX - t.ScaleY ) > 1e-3 || Math.Abs( t.ScaleY - t.ScaleZ ) > 1e-3) ) { nonUniform++; if ( ok ) nonUniformAgree++; }
			}
		}

		Console.WriteLine( $"entity/sector pairs at the same position {pairs}: matrices agree {agree}; with scale != 1: {scaledPairs}, agree {scaledAgree}; non-uniform scale: {nonUniform}, agree {nonUniformAgree}" );
		foreach ( var w in worst ) Console.WriteLine( "  " + w );
		return 0;
	}

	// Tw3.Tool world-layer <w2l path> [max] - list the placements of one layer: entities (type, position, rotation, scale, template, components) and sector objects (type, mesh, position, yaw)
	public static int LayerList( string path, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var map = PathHashes( index );
		var l = W2Layer.Parse( index.Read( path ) );
		Console.WriteLine( $"{path}: {l.ChunkCount} chunks, {l.Entities.Count} entities, sector objects {l.Sector?.Objects.Count ?? 0}" );
		foreach ( var e in l.Entities.Take( max ) )
		{
			var t = e.Transform;
			Console.WriteLine( $"  entity [{e.ChunkIndex}] {e.TypeName} pos ({t.X:F2}, {t.Y:F2}, {t.Z:F2}) rot r{t.Roll:F1} p{t.Pitch:F1} y{t.Yaw:F1} scale ({t.ScaleX:F2}, {t.ScaleY:F2}, {t.ScaleZ:F2}) template {e.Template ?? "-"} dist {e.StreamingDistance} comps [{string.Join( ", ", e.Components.Select( c => c.TypeName + (c.Mesh is not null ? " " + c.Mesh : "") ).Take( 6 ) )}]" );
		}

		if ( l.Sector is { } s )
			foreach ( var o in s.Objects.Take( max ) )
			{
				var res = o.HasResource && o.ResourceIndex < s.Resources.Count ? map.GetValueOrDefault( s.Resources[o.ResourceIndex].Hash ) : null;
				var m = o.HasTransform ? o.Matrix3() : [];
				var (x, y, z) = o.HasTransform ? o.Translation : (o.X, o.Y, o.Z);
				var yaw = o.HasTransform ? MathF.Atan2( m[1], m[0] ) * 180 / MathF.PI : 0;
				var sx = o.HasTransform ? MathF.Sqrt( m[0] * m[0] + m[1] * m[1] + m[2] * m[2] ) : 0;
				Console.WriteLine( $"  sector type {o.Type} pos ({x:F2}, {y:F2}, {z:F2}) yaw {yaw:F1} scaleX {sx:F2} {res ?? ""}" );
			}

		return 0;
	}

	static int Depth( W2LayerGroup g ) => 1 + (g.Groups.Count == 0 ? 0 : g.Groups.Max( Depth ));

	static void TallyTypes( Cr2wValue v, Dictionary<string, int> props, Dictionary<string, int> raw )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					Bump( props, f.TypeName );
					if ( f.Value is Cr2wRaw r ) Bump( raw, $"{f.Name} : {r.TypeName}" );
					else TallyTypes( f.Value, props, raw );
				}
				break;
			case Cr2wArray a:
				foreach ( var item in a.Items ) { if ( item is Cr2wRaw r ) Bump( raw, $"[] : {r.TypeName}" ); else TallyTypes( item, props, raw ); }
				break;
		}
	}

	// Tw3.Tool world-sweep [ext...]   - parse every file of .w2w .w2l .flyr .vbrush .env .srt (or the given extensions) with the typed reader;
	// report failures, chunk types, property types and undecoded (raw) values per extension. Also tallies bytes left after each chunk's property list.
	public static int Sweep( string[] exts )
	{
		if ( exts.Length == 0 ) exts = SweepExts;
		using var index = BundleIndex.Open( Bundles );
		foreach ( var ext in exts )
		{
			var files = index.Files.Where( f => f.Key.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ).ToList();
			Console.WriteLine( $"=== {ext}: {files.Count} files" );
			if ( files.Count == 0 ) continue;

			int ok = 0, bad = 0, chunkCount = 0, trailerChunks = 0;
			var failures = new Dictionary<string, int>();
			var chunkTypes = new Dictionary<string, int>();
			var trailers = new Dictionary<string, int>();
			var chunkFailures = new Dictionary<string, int>();
			var props = new Dictionary<string, int>();
			var raw = new Dictionary<string, int>();
			var watch = Stopwatch.StartNew();

			foreach ( var (path, entry) in files )
			{
				try
				{
					var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
					foreach ( var c in f.Chunks )
					{
						chunkCount++;
						Bump( chunkTypes, c.TypeName );
						Cr2wStruct tree;
						int end;
						try { tree = Cr2wReader.ReadChunk( f, c, out end ); }
						catch ( Exception ex )
						{
							// Per-chunk failures are tallied by chunk type (tiny chunks such as CClipMapCookedData have no property list at all).
							Bump( chunkFailures, $"{c.TypeName}: {(ex.Message.Length > 50 ? ex.Message[..50] : ex.Message)}" );
							if ( chunkFailures.Count <= 5 ) Console.WriteLine( $"  chunk FAIL {path} {c.TypeName} size {c.DataSize}: {ex.Message}" );
							continue;
						}

						if ( end < c.DataOffset + c.DataSize ) { trailerChunks++; Bump( trailers, c.TypeName ); }
						TallyTypes( tree, props, raw );
					}
					ok++;
				}
				catch ( Exception ex )
				{
					bad++;
					Bump( failures, ex.Message.Length > 80 ? ex.Message[..80] : ex.Message );
					if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" );
				}
			}

			Console.WriteLine( $"parsed {ok}, failed {bad}, {chunkCount} chunks in {watch.Elapsed.TotalSeconds:F0}s; chunks with bytes after the property list: {trailerChunks}" );
			foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"  fail {n,7}  {k}" );
			foreach ( var (k, n) in chunkFailures.OrderByDescending( x => x.Value ).Take( 15 ) ) Console.WriteLine( $"  chunk fail {n,7}  {k}" );
			Console.WriteLine( "chunk types:" );
			foreach ( var (k, n) in chunkTypes.OrderByDescending( x => x.Value ).Take( 400 ) ) Console.WriteLine( $"  {n,8}  {k}{(trailers.TryGetValue( k, out var t ) ? $"  (trailer in {t})" : "")}" );
			Console.WriteLine( "property types:" );
			foreach ( var (k, n) in props.OrderByDescending( x => x.Value ).Take( 60 ) ) Console.WriteLine( $"  {n,8}  {k}" );
			Console.WriteLine( "undecoded (raw) values:" );
			foreach ( var (k, n) in raw.OrderByDescending( x => x.Value ).Take( 30 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		}

		return 0;
	}
}
