using System.Buffers.Binary;
using Tw3.Archive;

/// <summary>Inventory of the sound cache: which codecs the WEMs use, and what the banks contain.</summary>
static class SoundDebug
{
	/// <summary>Prints the RIFF header facts for named loose WEMs.</summary>
	public static int Info( string cachePath, string[] names )
	{
		using var cache = SoundCache.Open( cachePath );

		// "--list <tag> <channels>" lists loose WEMs with that codec and channel count.
		if ( names.Length == 3 && names[0] == "--list" )
		{
			var tag = Convert.ToUInt16( names[1], 16 );
			var ch = int.Parse( names[2] );
			foreach ( var e in cache.Entries.Where( x => x.Name.EndsWith( ".wem" ) ) )
			{
				var d = cache.Read( e, 0, 0x18 );
				if ( BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( 0x14 ) ) == tag && BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( 0x16 ) ) == ch )
					Console.WriteLine( $"{e.Name} {e.Size}" );
			}
			return 0;
		}

		foreach ( var name in names )
		{
			if ( !cache.ByName.TryGetValue( name, out var e ) ) { Console.WriteLine( $"{name}: not found" ); continue; }
			var d = cache.Read( e, 0, (int)Math.Min( e.Size, 0x60 ) );
			Console.WriteLine( $"{name}: {e.Size} bytes, tag=0x{BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( 0x14 ) ):X4} ch={BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( 0x16 ) )} rate={BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( 0x18 ) )} fmtSize=0x{BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( 0x10 ) ):X}" );
		}
		return 0;
	}

	public static int Scan( string cachePath, string bundlesDir )
	{
		using var cache = SoundCache.Open( cachePath );
		Console.WriteLine( $"{cache.Entries.Count} entries ({cache.Entries.Count( e => e.Name.EndsWith( ".wem" ) )} wem, {cache.Entries.Count( e => e.Name.EndsWith( ".bnk" ) )} bnk)" );

		// Codec of every loose WEM: RIFF fmt chunk tag, channels, sample rate.
		var tally = new Dictionary<string, int>();
		long minSize = long.MaxValue;
		foreach ( var e in cache.Entries.Where( e => e.Name.EndsWith( ".wem" ) ) )
		{
			Span<byte> head = stackalloc byte[0x30];
			var data = cache.Read( e with { Size = Math.Min( e.Size, 0x30 ) } );
			data.CopyTo( head );
			var magic = System.Text.Encoding.ASCII.GetString( data, 0, 4 );
			var tag = magic == "RIFF" || magic == "RIFX" ? BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 0x14 ) ) : (ushort)0;
			var ch = magic == "RIFF" ? BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 0x16 ) ) : 0;
			var rate = magic == "RIFF" ? BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 0x18 ) ) : 0;
			var key = $"{magic} tag=0x{tag:X4} ch={ch} rate={rate}";
			tally[key] = tally.GetValueOrDefault( key ) + 1;
			minSize = Math.Min( minSize, e.Size );
		}

		Console.WriteLine( "\nloose WEM codecs:" );
		foreach ( var (k, n) in tally.OrderByDescending( p => p.Value ) ) Console.WriteLine( $"  {n,6}  {k}" );

		// What the banks contain: chunk list of every bank.
		var chunks = new Dictionary<string, int>();
		int embeddedWems = 0, banksWithData = 0;
		foreach ( var e in cache.Entries.Where( e => e.Name.EndsWith( ".bnk" ) ) )
		{
			var data = cache.Read( e );
			var found = new List<string>();
			for ( var at = 0; at + 8 <= data.Length; )
			{
				var id = System.Text.Encoding.ASCII.GetString( data, at, 4 );
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at + 4 ) );
				found.Add( id );
				if ( id == "DIDX" ) embeddedWems += size / 12;
				if ( id == "DATA" ) banksWithData++;
				at += 8 + size;
			}
			var key = string.Join( " ", found );
			chunks[key] = chunks.GetValueOrDefault( key ) + 1;
		}

		Console.WriteLine( $"\nbank chunk layouts ({embeddedWems} embedded WEMs, {banksWithData} banks with DATA):" );
		foreach ( var (k, n) in chunks.OrderByDescending( p => p.Value ).Take( 8 ) ) Console.WriteLine( $"  {n,5}  {k}" );

		// Where could readable names live?
		using var index = BundleIndex.Open( bundlesDir );
		Console.WriteLine( "\nbundle files that look sound-related:" );
		foreach ( var f in index.Files.Keys.Where( k => k.Contains( "soundbank", StringComparison.OrdinalIgnoreCase ) || k.EndsWith( ".bnk" ) || k.EndsWith( ".wem" ) || k.Contains( "audio", StringComparison.OrdinalIgnoreCase ) && k.EndsWith( ".xml" ) ).Take( 15 ) )
			Console.WriteLine( $"  {f}" );

		return 0;
	}
}
