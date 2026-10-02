using Tw3.Archive;

/// <summary>Works out how multi-slice textures (cubes, arrays) are laid out in texture.cache.</summary>
static class SliceDebug
{
	// Bytes per 4x4 block (or per pixel for RGBA8) for each cache format.
	static int BlockBytes( TextureFormat f ) => f switch
	{
		TextureFormat.Bc1 or TextureFormat.Bc4 => 8,
		TextureFormat.Bc2 or TextureFormat.Bc3 or TextureFormat.Bc5 or TextureFormat.Bc7 => 16,
		(TextureFormat)0x10 => 16, // BC6H
		_ => 0,
	};

	static long MipChain( TextureCacheEntry e, int mips )
	{
		long total = 0;
		int w = e.Width, h = e.Height;
		for ( var i = 0; i < mips; i++ )
		{
			var bb = BlockBytes( e.Format );
			total += bb == 0 ? (long)w * h * 4 : (long)((w + 3) / 4) * ((h + 3) / 4) * bb;
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}
		return total;
	}

	public static int Run( string cachePath )
	{
		using var cache = TextureCache.Open( cachePath );
		var multi = cache.Entries.Where( e => e.SliceCount != 1 || e.IsCube || TextureLayout.Classify( e ) == TextureKind.Unsupported ).ToList();
		Console.WriteLine( $"{multi.Count} textures are not plain single-slice" );

		Console.WriteLine( "\nformat / cube / slices -> count   (size == slices*chain | size == chain | other)" );
		foreach ( var g in multi.GroupBy( e => (e.FormatByte, e.IsCube, e.SliceCount) ).OrderByDescending( g => g.Count() ).Take( 25 ) )
		{
			int perSlice = 0, once = 0, other = 0;
			foreach ( var e in g )
			{
				var chain = MipChain( e, e.MipCount );
				if ( e.UncompressedSize == chain * Math.Max( 1, (int)e.SliceCount ) ) perSlice++;
				else if ( e.UncompressedSize == chain ) once++;
				else other++;
			}
			Console.WriteLine( $"  {g.Key.FormatByte:X2} cube={g.Key.IsCube,-5} slices={g.Key.SliceCount,3} -> {g.Count(),5}   ({perSlice} | {once} | {other})" );
		}

		Console.WriteLine( "\nsamples where size matches neither:" );
		foreach ( var e in multi.Where( e => { var c = MipChain( e, e.MipCount ); return e.UncompressedSize != c * Math.Max( 1, (int)e.SliceCount ) && e.UncompressedSize != c; } ).Take( 8 ) )
			Console.WriteLine( $"  {e.FormatByte:X2} {e.Width}x{e.Height} mips={e.MipCount} slices={e.SliceCount} cube={e.IsCube} size={e.UncompressedSize} chain={MipChain( e, e.MipCount )}  {e.Name}" );

		Console.WriteLine( "\nname extension by (cube, slices):" );
		foreach ( var g in multi.GroupBy( e => (e.IsCube, e.SliceCount == 6 ? "6" : "other", Path.GetExtension( e.Name ).ToLowerInvariant()) ).OrderByDescending( g => g.Count() ).Take( 12 ) )
			Console.WriteLine( $"  cube={g.Key.IsCube,-5} slices={g.Key.Item2,-5} ext={g.Key.Item3,-10} {g.Count()}" );

		Console.WriteLine( "\nformat 0x10 shapes (w x h, mips, size/slices -> bytes per pixel):" );
		foreach ( var g in cache.Entries.Where( e => e.FormatByte == 0x10 ).GroupBy( e => (e.Width, e.Height, e.MipCount, e.SliceCount, e.UncompressedSize) ).OrderByDescending( g => g.Count() ).Take( 8 ) )
			Console.WriteLine( $"  {g.Key.Width}x{g.Key.Height} mips={g.Key.MipCount} slices={g.Key.SliceCount} size={g.Key.UncompressedSize} -> {(double)g.Key.UncompressedSize / g.Key.SliceCount / (g.Key.Width * g.Key.Height):0.###} B/px   x{g.Count()}  type2={g.First().Type2:X2}" );

		Console.WriteLine( "\nformats that aren't block-known (non-multi):" );
		foreach ( var g in cache.Entries.GroupBy( e => e.FormatByte ).Where( g => BlockBytes( (TextureFormat)g.Key ) == 0 && g.Key != 0 && g.Key != 0xFD ) )
			Console.WriteLine( $"  {g.Key:X2}: {g.Count()}" );

		return 0;
	}
}
