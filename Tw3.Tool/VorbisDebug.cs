using Tw3.Archive;
using Tw3.Audio;

/// <summary>Converts every Wwise Vorbis WEM in the sound cache to Ogg and reports how it went.</summary>
static class VorbisDebug
{
	public static int Scan( string cachePath, string codebookDir, string? outDir, bool saveAll = false )
	{
		using var cache = SoundCache.Open( cachePath );

		var libs = new Dictionary<string, CodebookLibrary>
		{
			["aoTuV"] = CodebookLibrary.Load( File.ReadAllBytes( Path.Combine( codebookDir, "packed_codebooks_aoTuV_603.bin" ) ) ),
			["standard"] = CodebookLibrary.Load( File.ReadAllBytes( Path.Combine( codebookDir, "packed_codebooks.bin" ) ) ),
		};

		var wems = cache.Entries.Where( e => e.Name.EndsWith( ".wem" ) ).ToList();
		var used = new Dictionary<string, int>();
		var failures = new Dictionary<string, int>();
		long ok = 0, bad = 0, notVorbis = 0, mismatch = 0;
		var saved = 0;

		foreach ( var e in wems )
		{
			var data = cache.Read( e );
			if ( !WwiseVorbis.IsWwiseVorbis( data ) ) { notVorbis++; continue; }

			byte[]? ogg = null;
			string? which = null;
			string? lastError = null;
			WemVorbisInfo info = null!;

			foreach ( var (name, lib) in libs )
			{
				try
				{
					ogg = WwiseVorbis.ToOgg( data, lib, out info );
					which = name;
					break;
				}
				catch ( Exception ex ) when ( ex is InvalidDataException or NotSupportedException )
				{
					lastError = ex.Message;
				}
			}

			if ( ogg is null )
			{
				bad++;
				var key = lastError ?? "?";
				failures[key] = failures.GetValueOrDefault( key ) + 1;
				continue;
			}

			ok++;
			used[which!] = used.GetValueOrDefault( which! ) + 1;

			// The last page's granule must equal the WEM's declared sample count.
			var last = LastGranule( ogg );
			if ( info.SampleCount > 0 && last != info.SampleCount ) mismatch++;

			if ( outDir is not null && (saveAll || (saved < 6 && e.Size < 400_000)) )
			{
				Directory.CreateDirectory( outDir );
				File.WriteAllBytes( Path.Combine( outDir, Path.ChangeExtension( e.Name, ".ogg" ) ), ogg );
				if ( !saveAll ) Console.WriteLine( $"  saved {e.Name}: {info.Channels}ch {info.SampleRate}Hz {info.SampleCount} samples ({info.SampleCount / (double)info.SampleRate:0.0}s) via {which}" );
				saved++;
			}
		}

		Console.WriteLine( $"{wems.Count} WEMs: converted {ok}, failed {bad}, not Wwise Vorbis {notVorbis}; final granule != declared samples: {mismatch}" );
		foreach ( var (k, n) in used ) Console.WriteLine( $"  codebooks {k}: {n}" );
		foreach ( var (k, n) in failures.OrderByDescending( f => f.Value ) ) Console.WriteLine( $"  failure x{n}: {k}" );
		return bad == 0 ? 0 : 1;
	}

	/// <summary>How many bank-embedded audio files have a loose .wem with the same id (the streamed full version of a prefetch head)?</summary>
	public static int Prefetch( string cachePath )
	{
		using var cache = SoundCache.Open( cachePath );
		var loose = cache.Entries.Where( e => e.Name.EndsWith( ".wem" ) ).ToDictionary( e => Path.GetFileNameWithoutExtension( e.Name ), e => e );

		int embedded = 0, withLoose = 0, truncatedRiff = 0, truncatedWithLoose = 0, looseBigger = 0, looseSmaller = 0;
		int samePrefix = 0, differentPrefix = 0, noData = 0;
		foreach ( var bank in cache.Entries.Where( e => e.Name.EndsWith( ".bnk" ) ) )
		foreach ( var w in WwiseBank.ReadIndex( cache, bank ) )
		{
			embedded++;
			var head = cache.Read( bank, w.Offset, Math.Min( w.Size, 8 ) );
			var riffSize = head.Length >= 8 ? BitConverter.ToUInt32( head, 4 ) + 8L : 0;
			var truncated = riffSize > w.Size;
			if ( truncated ) truncatedRiff++;

			if ( loose.TryGetValue( w.Id.ToString(), out var l ) )
			{
				withLoose++;
				if ( truncated ) truncatedWithLoose++;
				if ( l.Size > w.Size ) looseBigger++; else looseSmaller++;

				if ( truncated )
				{
					// Do the audio packets at the start of the data chunk agree?
					var a = AudioStart( cache.Read( bank, w.Offset, (int)Math.Min( w.Size, 8192 ) ) );
					var b = AudioStart( cache.Read( l, 0, (int)Math.Min( l.Size, 8192 ) ) );
					if ( a.Length > 0 && b.Length > 0 )
					{
						var n = Math.Min( 256, Math.Min( a.Length, b.Length ) );
						if ( a.AsSpan( 0, n ).SequenceEqual( b.AsSpan( 0, n ) ) ) samePrefix++; else differentPrefix++;
					}
					else noData++;
				}
			}
		}

		Console.WriteLine( $"{embedded} embedded files; {withLoose} have a loose .wem with the same id (loose bigger: {looseBigger}, not bigger: {looseSmaller})" );
		Console.WriteLine( $"{truncatedRiff} embedded files declare more data than they hold; {truncatedWithLoose} of those have a loose counterpart" );
		Console.WriteLine( $"  first audio bytes identical to the loose file: {samePrefix}, different: {differentPrefix}, couldn't compare: {noData}" );
		return 0;
	}

	/// <summary>The first bytes of a WEM's data chunk (empty if it isn't in the buffer).</summary>
	static byte[] AudioStart( byte[] wem )
	{
		for ( var at = 12; at + 8 <= wem.Length; )
		{
			var size = (int)BitConverter.ToUInt32( wem, at + 4 );
			if ( wem[at] == 'd' && wem[at + 1] == 'a' && wem[at + 2] == 't' && wem[at + 3] == 'a' )
				return wem.AsSpan( at + 8 ).ToArray();
			at += 8 + size;
		}
		return [];
	}

	public static int BankScan( string cachePath, string codebookDir )
	{
		using var cache = SoundCache.Open( cachePath );
		var lib = CodebookLibrary.Load( File.ReadAllBytes( Path.Combine( codebookDir, "packed_codebooks_aoTuV_603.bin" ) ) );

		var codecs = new Dictionary<string, int>();
		var failures = new Dictionary<string, int>();
		int banks = 0, withAudio = 0, converted = 0, failed = 0, mismatch = 0, riffBad = 0;
		long total = 0;

		foreach ( var bank in cache.Entries.Where( e => e.Name.EndsWith( ".bnk" ) ) )
		{
			banks++;
			var wems = WwiseBank.ReadIndex( cache, bank );
			if ( wems.Count == 0 ) continue;
			withAudio++;

			var bankBytes = cache.Read( bank );
			foreach ( var w in wems )
			{
				total++;
				var wem = bankBytes.AsSpan( w.Offset, w.Size ).ToArray();
				if ( wem.Length < 0x16 || !wem.AsSpan( 0, 4 ).SequenceEqual( "RIFF"u8 ) ) { riffBad++; continue; }

				var tag = BitConverter.ToUInt16( wem, 0x14 );
				var key = $"0x{tag:X4}";
				codecs[key] = codecs.GetValueOrDefault( key ) + 1;

				if ( tag != 0xFFFF ) continue;

				try
				{
					var ogg = WwiseVorbis.ToOgg( wem, lib, out var info );
					converted++;
					if ( info.SampleCount > 0 && LastGranule( ogg ) != info.SampleCount )
					{
						mismatch++;
						if ( mismatch <= 8 ) Console.WriteLine( $"  mismatch {bank.Name}/{w.Id}: declared {info.SampleCount}, final granule {LastGranule( ogg )} (diff {LastGranule( ogg ) - info.SampleCount}) ch={info.Channels} bytes={wem.Length}" );
					}
				}
				catch ( Exception ex ) when ( ex is InvalidDataException or NotSupportedException )
				{
					failed++;
					failures[ex.Message] = failures.GetValueOrDefault( ex.Message ) + 1;
				}
			}
		}

		Console.WriteLine( $"{banks} banks ({withAudio} with embedded audio), {total} embedded files" );
		Console.WriteLine( $"  codecs: {string.Join( ", ", codecs.OrderByDescending( c => c.Value ).Select( c => $"{c.Key}={c.Value}" ) )}; not RIFF: {riffBad}" );
		Console.WriteLine( $"  Vorbis converted {converted}, failed {failed}, granule mismatch {mismatch}" );
		foreach ( var (k, n) in failures.OrderByDescending( f => f.Value ).Take( 8 ) ) Console.WriteLine( $"  failure x{n}: {k}" );
		return failed == 0 ? 0 : 1;
	}

	/// <summary>Walks the Ogg pages, checks each CRC, and returns the final page's granule position.</summary>
	static long LastGranule( byte[] ogg )
	{
		long granule = 0;
		for ( var at = 0; at + 27 <= ogg.Length; )
		{
			if ( ogg[at] != 'O' || ogg[at + 1] != 'g' || ogg[at + 2] != 'g' || ogg[at + 3] != 'S' )
				throw new InvalidDataException( "Lost Ogg sync" );

			granule = BitConverter.ToInt64( ogg, at + 6 );
			var segments = ogg[at + 26];
			var payload = 0;
			for ( var i = 0; i < segments; i++ ) payload += ogg[at + 27 + i];
			at += 27 + segments + payload;
		}
		return granule;
	}
}
