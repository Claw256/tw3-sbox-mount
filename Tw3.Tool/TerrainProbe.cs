using System.Buffers.Binary;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Offline checks of terrain tiles (.w2ter): parse sweep, world parameters, stitched heightmaps and per-tile map renders. See docs\FORMATS.md "Terrain".</summary>
static class TerrainProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";
	static readonly string Out = Path.Combine( Path.GetTempPath(), "terrain_out" );

	static string TilePath( string level, int row, int col ) => $"{level.TrimEnd( '/', '\\' )}/terrain_tiles/tile_{row}_x_{col}_res256.w2ter";

	// Tw3.Tool terrain-sweep - parse every .w2ter, load its buffers, check sizes, the stored min/max heights and that the second level is a 2x decimation of the first
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );
		int total = 0, failed = 0, minMaxBad = 0, mipBad = 0, colorBad = 0, mipChecked = 0;
		var tally = new SortedDictionary<string, int>();
		void Count( string k ) => tally[k] = tally.GetValueOrDefault( k ) + 1;

		foreach ( var path in index.Files.Keys.Where( p => p.EndsWith( ".w2ter", StringComparison.OrdinalIgnoreCase ) ).OrderBy( p => p, StringComparer.Ordinal ) )
		{
			total++;
			try
			{
				var t = W2Terrain.Parse( index.Read( path ) );
				Count( $"version {t.FileVersion}" );
				Count( $"collision {t.CollisionType}" );
				Count( $"levels {string.Join( "+", t.Levels.Select( l => l.Resolution ) )} tileRes {t.TileResolution}" );
				Count( "buffer entries " + string.Join( ",", t.Levels.SelectMany( l => new[] { l.HeightBuffer, l.ControlBuffer, l.ColorBuffer } ) ) );
				for ( var i = 1; i < t.Levels.Count; i++ ) if ( t.Levels[i].Resolution * 2 != t.Levels[i - 1].Resolution ) Count( "LEVEL NOT HALF" );

				var maps = new List<(ushort[] h, ushort[] c)>();
				foreach ( var l in t.Levels )
				{
					var h = W2Terrain.ReadU16Map( index.Read( t.BufferPath( path, l.HeightBuffer ) ), l.Resolution );
					var c = W2Terrain.ReadU16Map( index.Read( t.BufferPath( path, l.ControlBuffer ) ), l.Resolution );
					if ( l.ColorBuffer >= 0 && index.Read( t.BufferPath( path, l.ColorBuffer ) ).Length != l.Resolution * l.Resolution / 2 ) colorBad++;
					maps.Add( (h, c) );
				}

				var h0 = maps[0].h;
				if ( h0.Min() != t.MinHeightValue || h0.Max() != t.MaxHeightValue ) { minMaxBad++; if ( minMaxBad <= 3 ) Console.WriteLine( $"  minmax {path}: stored {t.MinHeightValue}..{t.MaxHeightValue}, data {h0.Min()}..{h0.Max()}" ); }

				for ( var lv = 1; lv < maps.Count; lv++ )
				{
					mipChecked++;
					var r1 = t.Levels[lv].Resolution; var rp = t.Levels[lv - 1].Resolution; var hp = maps[lv - 1].h; var cp = maps[lv - 1].c;
					var ok = true;
					for ( var y = 0; y < r1 && ok; y++ )
						for ( var x = 0; x < r1; x++ )
							if ( maps[lv].h[y * r1 + x] != hp[y * 2 * rp + x * 2] || maps[lv].c[y * r1 + x] != cp[y * 2 * rp + x * 2] ) { ok = false; break; }
					if ( !ok ) mipBad++;
				}
			}
			catch ( Exception ex ) { failed++; Console.WriteLine( $"  FAIL {path}: {ex.GetType().Name} {ex.Message}" ); }
		}

		Console.WriteLine( $"{total} tiles, {failed} failed; stored min/max != data: {minMaxBad}; level1 != 2x decimation of level0 (of {mipChecked}): {mipBad}; colour buffer size != BC1: {colorBad}" );
		foreach ( var (k, v) in tally ) Console.WriteLine( $"  {v,6}  {k}" );
		return failed == 0 ? 0 : 1;
	}

	static float F( Cr2wStruct s, string n ) => (float)(s.Get<Cr2wScalar>( n )?.Real ?? 0);

	// Tw3.Tool terrain-world <w2w path> [levelDir] - the CClipMap parameters of a world and a check of height scale against tileHeightRanges
	public static int World( string w2wPath, string? levelDir )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( w2wPath ) );
		var chunk = file.Chunks.First( c => c.TypeName == "CClipMap" );
		var clip = Cr2wReader.ReadChunk( file, chunk, out _ );
		foreach ( var f in clip.Fields )
			if ( f.Value is Cr2wScalar s ) Console.WriteLine( $"  {f.Name} = {s.Text ?? (s.Real != 0 ? s.Real.ToString() : s.Integer.ToString())}" );
		var corner = clip.Get<Cr2wStruct>( "terrainCorner" )!;
		Console.WriteLine( $"  terrainCorner = {F( corner, "X" )}, {F( corner, "Y" )}, {F( corner, "Z" )}" );
		if ( levelDir is null ) return 0;

		var lo = F( clip, "lowestElevation" );
		var hi = F( clip, "highestElevation" );
		var n = (int)clip.Get<Cr2wScalar>( "numTilesPerEdge" )!.Integer;
		var ranges = clip.Get<Cr2wArray>( "tileHeightRanges" )!.Items.Cast<Cr2wStruct>().Select( v => (F( v, "X" ), F( v, "Y" )) ).ToArray();
		Console.WriteLine( $"  tileHeightRanges: {ranges.Length}" );

		foreach ( var (name, divisor) in new[] { ("/65535", 65535f), ("/65536", 65536f) } )
			foreach ( var transposed in new[] { false, true } )
			{
				double worst = 0, sum = 0; var count = 0;
				for ( var r = 0; r < n; r++ )
					for ( var c = 0; c < n; c++ )
					{
						var t = W2Terrain.Parse( index.Read( TilePath( levelDir, r, c ) ) );
						var (rmin, rmax) = ranges[transposed ? c * n + r : r * n + c];
						var pmin = lo + t.MinHeightValue / divisor * (hi - lo);
						var pmax = lo + t.MaxHeightValue / divisor * (hi - lo);
						var d = Math.Max( Math.Abs( pmin - rmin ), Math.Abs( pmax - rmax ) );
						worst = Math.Max( worst, d ); sum += d; count++;
					}
				Console.WriteLine( $"  height = lowest + h {name} * (highest - lowest), range index {(transposed ? "col*N+row" : "row*N+col")}: max |error| {worst:F4} m, mean {sum / count:F4} m" );
			}
		return 0;
	}

	static ushort[] LoadHeight( BundleIndex index, string path, out W2Terrain t )
	{
		t = W2Terrain.Parse( index.Read( path ) );
		return W2Terrain.ReadU16Map( index.Read( t.BufferPath( path, t.Levels[0].HeightBuffer ) ), t.Levels[0].Resolution );
	}

	// Tw3.Tool terrain-stitch <levelDir> <out.png> [tilesPerEdge] - joins all tiles into one greyscale heightmap (tile row down, column right, as named) and prints edge-continuity numbers
	public static int Stitch( string level, string outPath, int n )
	{
		Directory.CreateDirectory( Out );
		using var index = BundleIndex.Open( Bundles );
		var tiles = new ushort[n, n][];
		var res = 0;
		for ( var r = 0; r < n; r++ )
			for ( var c = 0; c < n; c++ )
			{
				tiles[r, c] = LoadHeight( index, TilePath( level, r, c ), out var t );
				res = t.Levels[0].Resolution;
			}

		// Edge metrics: for each adjacent pair (tile index +1 in column, or +1 in row), compare every edge of A with every edge of B (forward and reversed). The true neighbour pairing has the smallest difference.
		ushort[] Edge( ushort[] m, int which, bool rev )
		{
			var e = new ushort[res];
			for ( var i = 0; i < res; i++ )
			{
				var k = rev ? res - 1 - i : i;
				e[i] = which switch { 0 => m[k * res], 1 => m[k * res + res - 1], 2 => m[k], _ => m[(res - 1) * res + k] }; // 0 left, 1 right, 2 top (row 0), 3 bottom
			}
			return e;
		}
		var names = new[] { "left", "right", "top", "bottom" };
		foreach ( var dirName in new[] { "column+1", "row+1" } )
		{
			var score = new double[4, 4, 2];
			var pairs = 0;
			for ( var r = 0; r < n - (dirName == "row+1" ? 1 : 0); r++ )
				for ( var c = 0; c < n - (dirName == "column+1" ? 1 : 0); c++ )
				{
					var a = tiles[r, c];
					var b = dirName == "column+1" ? tiles[r, c + 1] : tiles[r + 1, c];
					pairs++;
					for ( var ea = 0; ea < 4; ea++ )
						for ( var eb = 0; eb < 4; eb++ )
							for ( var rv = 0; rv < 2; rv++ )
							{
								var x = Edge( a, ea, false ); var y = Edge( b, eb, rv == 1 );
								double s = 0;
								for ( var i = 0; i < res; i++ ) s += Math.Abs( x[i] - y[i] );
								score[ea, eb, rv] += s / res;
							}
				}
			var list = new List<(double, string)>();
			for ( var ea = 0; ea < 4; ea++ )
				for ( var eb = 0; eb < 4; eb++ )
					for ( var rv = 0; rv < 2; rv++ )
						list.Add( (score[ea, eb, rv] / pairs, $"A.{names[ea]} vs B.{names[eb]}{(rv == 1 ? " reversed" : "")}") );
			Console.WriteLine( $"neighbour {dirName}: best edge pairings (mean |dh| in u16 units over {pairs} pairs; 1 u16 step = {82.0 / 65535 * 1000:F2} mm in White Orchard)" );
			foreach ( var (s, l) in list.OrderBy( v => v.Item1 ).Take( 3 ) ) Console.WriteLine( $"    {s,10:F2}  {l}" );
		}

		// Reference: typical difference between adjacent pixels inside a tile
		double inner = 0; long cnt = 0;
		for ( var r = 0; r < n; r++ )
			for ( var c = 0; c < n; c++ )
				for ( var y = 0; y < res; y++ )
					for ( var x = 0; x < res - 1; x++ ) { inner += Math.Abs( tiles[r, c][y * res + x] - tiles[r, c][y * res + x + 1] ); cnt++; }
		Console.WriteLine( $"mean |dh| between horizontally adjacent pixels inside tiles: {inner / cnt:F2}" );

		var size = n * res;
		var all = new ushort[size * size];
		for ( var r = 0; r < n; r++ )
			for ( var c = 0; c < n; c++ )
				for ( var y = 0; y < res; y++ )
					Array.Copy( tiles[r, c], y * res, all, (r * res + y) * size + c * res, res );
		var lo = all.Min(); var hi = all.Max();
		var rgba = new byte[size * size * 4];
		for ( var i = 0; i < all.Length; i++ )
		{
			var v = (byte)((all[i] - lo) * 255 / Math.Max( 1, hi - lo ));
			rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = v; rgba[i * 4 + 3] = 255;
		}
		File.WriteAllBytes( outPath, TextureDebug.EncodePng( rgba, size, size ) );
		Console.WriteLine( $"wrote {outPath}: {size}x{size}, u16 range {lo}..{hi}" );
		return 0;
	}

	// Tw3.Tool terrain-tile <path> <outPrefix> - writes height, control-map field and colour-map PNGs of one tile and prints control-map statistics
	public static int Tile( string path, string prefix )
	{
		Directory.CreateDirectory( Out );
		using var index = BundleIndex.Open( Bundles );
		var t = W2Terrain.Parse( index.Read( path ) );
		var l = t.Levels[0];
		var h = W2Terrain.ReadU16Map( index.Read( t.BufferPath( path, l.HeightBuffer ) ), l.Resolution );
		var c = W2Terrain.ReadU16Map( index.Read( t.BufferPath( path, l.ControlBuffer ) ), l.Resolution );
		var n = l.Resolution;
		Console.WriteLine( $"{path}: v{t.FileVersion} {t.CollisionType} height {t.MinHeightValue}..{t.MaxHeightValue}" );
		void Hist( string label, Func<ushort, int> f, int max )
		{
			var hist = new int[max];
			foreach ( var v in c ) hist[f( v )]++;
			Console.WriteLine( $"  {label}: " + string.Join( " ", hist.Select( ( k, i ) => (k, i) ).Where( x => x.k > 0 ).Select( x => $"{x.i}:{x.k}" ) ) );
		}
		Hist( "bits0-4", v => v & 31, 32 );
		Hist( "bits5-9", v => (v >> 5) & 31, 32 );
		Hist( "bits10-15", v => v >> 10, 64 );
		Hist( "bit15", v => v >> 15, 2 );

		var rgba = new byte[n * n * 4];
		var lo = h.Min(); var hi = h.Max();
		for ( var i = 0; i < h.Length; i++ ) { var v = (byte)((h[i] - lo) * 255 / Math.Max( 1, hi - lo )); rgba[i * 4] = rgba[i * 4 + 1] = rgba[i * 4 + 2] = v; rgba[i * 4 + 3] = 255; }
		File.WriteAllBytes( Path.Combine( Out, prefix + "_height.png" ), TextureDebug.EncodePng( rgba, n, n ) );

		// control: R = base texture, G = overlay texture, B = blend (hypothesis 5/5/6 bits, scaled for display)
		for ( var i = 0; i < c.Length; i++ ) { rgba[i * 4] = (byte)((c[i] & 31) * 8); rgba[i * 4 + 1] = (byte)(((c[i] >> 5) & 31) * 8); rgba[i * 4 + 2] = (byte)((c[i] >> 10) * 4); rgba[i * 4 + 3] = 255; }
		File.WriteAllBytes( Path.Combine( Out, prefix + "_control.png" ), TextureDebug.EncodePng( rgba, n, n ) );

		var col = BcDecoder.Decode( BcDecoder.Kind.Bc1, n, n, index.Read( t.BufferPath( path, l.ColorBuffer ) ) );
		File.WriteAllBytes( Path.Combine( Out, prefix + "_color.png" ), TextureDebug.EncodePng( col, n, n ) );
		Console.WriteLine( $"wrote {prefix}_height/_control/_color.png in {Out}" );
		return 0;
	}
}

