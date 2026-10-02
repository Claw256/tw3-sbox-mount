using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Tw3.Archive;
using Tw3.Audio;

/// <summary>
/// opus-scan                       - decode every Wwise Opus WEM in soundspc.cache and report sanity stats, then sample bank-embedded WEMs
/// opus-wav &lt;entryName&gt; &lt;out.wav&gt; - decode one WEM to a 16-bit PCM WAV
/// opus-dump &lt;channels&gt;            - hex/chunk dump of the first two Opus WEMs with that channel count
/// </summary>
static class OpusDebug
{
	record Stats( string Name, int Channels, long Declared, long Decoded, int Peak, double ClipFraction, double Rms, double Zcr, double RmsVariation, double[] ChannelZcr, double[] ChannelRms, bool HasLoop, string? Error, bool Truncated = false );

	public static int Run( string command, string[] args, string cachePath )
	{
		using var cache = SoundCache.Open( cachePath );
		if ( command == "opus-dump" ) return Dump( cache, int.Parse( args[1] ) );
		if ( command == "opus-wav" ) return Wav( cache, args[1], args[2] );
		return Scan( cache, args.Length > 1 ? int.Parse( args[1] ) : 300 );
	}

	static int Wav( SoundCache cache, string name, string outPath )
	{
		if ( !cache.ByName.TryGetValue( name, out var entry ) && !cache.ByName.TryGetValue( name + ".wem", out entry ) )
		{
			Console.WriteLine( $"no such entry: {name}" );
			return 1;
		}

		var pcm = WwiseOpus.Decode( cache.Read( entry ) );
		using var fs = File.Create( outPath );
		using var w = new BinaryWriter( fs );
		var dataBytes = pcm.Samples.Length * 2;
		w.Write( Encoding.ASCII.GetBytes( "RIFF" ) ); w.Write( 36 + dataBytes ); w.Write( Encoding.ASCII.GetBytes( "WAVEfmt " ) );
		w.Write( 16 ); w.Write( (short)1 ); w.Write( (short)pcm.Channels ); w.Write( pcm.SampleRate );
		w.Write( pcm.SampleRate * pcm.Channels * 2 ); w.Write( (short)(pcm.Channels * 2) ); w.Write( (short)16 );
		w.Write( Encoding.ASCII.GetBytes( "data" ) ); w.Write( dataBytes );
		var bytes = new byte[dataBytes];
		Buffer.BlockCopy( pcm.Samples, 0, bytes, 0, dataBytes );
		w.Write( bytes );
		Console.WriteLine( $"{entry.Name}: {pcm.Channels}ch {pcm.SampleRate}Hz {pcm.FrameCount} frames ({(double)pcm.FrameCount / pcm.SampleRate:F2}s) loop={pcm.LoopStart}..{pcm.LoopEnd} -> {outPath}" );
		return 0;
	}

	static int Dump( SoundCache cache, int want )
	{
		var n = 0;
		foreach ( var e in cache.Entries.Where( e => e.Name.EndsWith( ".wem" ) ) )
		{
			var d = cache.Read( e );
			if ( !WwiseOpus.IsWwiseOpus( d ) || BinaryPrimitives.ReadUInt16LittleEndian( d.AsSpan( 0x16 ) ) != want ) continue;
			Console.WriteLine( $"{e.Name} size={d.Length}" );
			for ( var i = 0; i < 0x40; i += 16 )
				Console.WriteLine( $"{i:X4}: " + string.Join( " ", d.Skip( i ).Take( 16 ).Select( b => b.ToString( "X2" ) ) ) );
			for ( var at = 12; at + 8 <= d.Length; )
			{
				var id = Encoding.ASCII.GetString( d, at, 4 );
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at + 4 ) );
				Console.WriteLine( $"  chunk {id} @0x{at:X} size={size}" );
				at += 8 + size + ( size & 1 );
			}
			if ( ++n >= 2 ) break;
		}
		return 0;
	}

	static Stats Analyze( string name, byte[] wem, bool lenient = false )
	{
		try
		{
			var declared = BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( 0x2C ) );
			var truncated = lenient && (long)BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( 4 ) ) + 8 > wem.Length;
			var pcm = WwiseOpus.Decode( wem, truncated );
			var ch = pcm.Channels;
			var frames = pcm.FrameCount;
			var s = pcm.Samples;

			int peak = 0, clipped = 0;
			double sumSq = 0;
			var chSq = new double[ch];
			var chZc = new long[ch];
			var prev = new short[ch];
			long zc = 0;
			for ( var i = 0; i < frames; i++ )
				for ( var c = 0; c < ch; c++ )
				{
					int v = s[i * ch + c];
					var a = Math.Abs( v );
					if ( a > peak ) peak = a;
					if ( v >= 32767 || v <= -32768 ) clipped++;
					sumSq += (double)v * v;
					chSq[c] += (double)v * v;
					if ( i > 0 && ( v < 0 ) != ( prev[c] < 0 ) ) { zc++; chZc[c]++; }
					prev[c] = (short)v;
				}

			// RMS over 100 ms windows (channel-averaged), coefficient of variation over non-silent windows
			var win = pcm.SampleRate / 10;
			var rmss = new List<double>();
			for ( var at = 0; at + win <= frames; at += win )
			{
				double q = 0;
				for ( var i = at * ch; i < ( at + win ) * ch; i++ ) q += (double)s[i] * s[i];
				rmss.Add( Math.Sqrt( q / ( win * ch ) ) );
			}
			var mean = rmss.Count > 0 ? rmss.Average() : 0;
			var variation = mean > 0 ? Math.Sqrt( rmss.Sum( r => ( r - mean ) * ( r - mean ) ) / rmss.Count ) / mean : 0;

			var hasLoop = pcm.LoopStart.HasValue;
			return new Stats( name, ch, declared, frames, peak, (double)clipped / Math.Max( 1, s.Length ),
				Math.Sqrt( sumSq / Math.Max( 1, s.Length ) ), (double)zc / Math.Max( 1, (long)( frames - 1 ) * ch ), variation,
				chZc.Select( z => (double)z / Math.Max( 1, frames - 1 ) ).ToArray(), chSq.Select( q => Math.Sqrt( q / Math.Max( 1, frames ) ) ).ToArray(), hasLoop, null, truncated );
		}
		catch ( Exception ex )
		{
			return new Stats( name, 0, 0, 0, 0, 0, 0, 0, 0, [], [], false, ex.GetType().Name + ": " + ex.Message );
		}
	}

	static int Scan( SoundCache cache, int bankSample )
	{
		var wems = cache.Entries.Where( e => e.Name.EndsWith( ".wem" ) ).Select( e => (e, d: cache.Read( e )) ).Where( p => WwiseOpus.IsWwiseOpus( p.d ) ).ToList();
		Console.WriteLine( $"{wems.Count} Wwise Opus WEMs in cache" );

		var sw = System.Diagnostics.Stopwatch.StartNew();
		var results = new ConcurrentBag<Stats>();
		Parallel.ForEach( wems, p => results.Add( Analyze( p.e.Name, p.d ) ) );
		Console.WriteLine( $"decoded in {sw.Elapsed.TotalSeconds:F1}s" );

		var ok = results.Where( r => r.Error == null ).ToList();
		var bad = results.Where( r => r.Error != null ).ToList();
		Console.WriteLine( $"OK {ok.Count}, failed {bad.Count}" );
		foreach ( var g in bad.GroupBy( b => b.Error ).OrderByDescending( g => g.Count() ) )
			Console.WriteLine( $"  FAIL x{g.Count()}: {g.Key}  e.g. {g.First().Name}" );

		Report( "cache", ok );

		// Bank-embedded WEMs
		var codecs = new SortedDictionary<string, int>();
		var opusInBanks = new List<(string name, byte[] wem)>();
		int embedded = 0, bankCount = 0;
		foreach ( var e in cache.Entries.Where( e => e.Name.EndsWith( ".bnk" ) ) )
		{
			var d = cache.Read( e );
			bankCount++;
			int didx = -1, didxSize = 0, data = -1;
			for ( var at = 0; at + 8 <= d.Length; )
			{
				var id = Encoding.ASCII.GetString( d, at, 4 );
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at + 4 ) );
				if ( id == "DIDX" ) { didx = at + 8; didxSize = size; }
				if ( id == "DATA" ) data = at + 8;
				at += 8 + size;
			}
			if ( didx < 0 || data < 0 ) continue;
			for ( var i = 0; i < didxSize / 12; i++ )
			{
				var wid = BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( didx + i * 12 ) );
				var off = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( didx + i * 12 + 4 ) );
				var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( didx + i * 12 + 8 ) );
				embedded++;
				string key;
				if ( data + off + size > d.Length || size < 0x16 ) key = "truncated/short";
				else
				{
					var w = d.AsSpan( data + off, size );
					if ( w[0] == 'R' && w[1] == 'I' && w[2] == 'F' && ( w[3] == 'F' || w[3] == 'X' ) )
					{
						var tag = BinaryPrimitives.ReadUInt16LittleEndian( w.Slice( 0x14 ) );
						key = $"{Encoding.ASCII.GetString( w.Slice( 0, 4 ) )} tag=0x{tag:X4} ch={BinaryPrimitives.ReadUInt16LittleEndian( w.Slice( 0x16 ) )}";
						if ( tag == WwiseOpus.FormatTag ) opusInBanks.Add( ($"{e.Name}#{wid}", w.ToArray()) );
					}
					else key = "non-RIFF " + Encoding.ASCII.GetString( w.Slice( 0, 4 ) ).Replace( '\0', '.' );
				}
				codecs[key] = codecs.GetValueOrDefault( key ) + 1;
			}
		}

		Console.WriteLine( $"\n{bankCount} banks, {embedded} embedded WEMs; codec mix:" );
		foreach ( var (k, n) in codecs.OrderByDescending( p => p.Value ) ) Console.WriteLine( $"  {n,6}  {k}" );

		var step = Math.Max( 1, opusInBanks.Count / Math.Max( 1, bankSample ) );
		var sample = opusInBanks.Where( ( _, i ) => i % step == 0 ).ToList();
		var bres = new ConcurrentBag<Stats>();
		Parallel.ForEach( sample, p => bres.Add( Analyze( p.name, p.wem, true ) ) );
		var bok = bres.Where( r => r.Error == null ).ToList();
		Console.WriteLine( $"\nbank Opus WEMs: {opusInBanks.Count} total, sampled {sample.Count}: OK {bok.Count}, failed {bres.Count - bok.Count}" );
		foreach ( var g in bres.Where( r => r.Error != null ).GroupBy( b => b.Error ) )
			Console.WriteLine( $"  FAIL x{g.Count()}: {g.Key}  e.g. {g.First().Name}" );
		foreach ( var f in bres.Where( r => r.Error != null ).Take( 4 ) )
			Console.WriteLine( "    " + f.Name + ": " + Describe( opusInBanks.First( o => o.name == f.Name ).wem ) );
		Report( "banks", bok );
		return bad.Count == 0 ? 0 : 1;
	}

	static string Describe( byte[] d )
	{
		var sb = new StringBuilder( $"size={d.Length} riffSize={BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( 4 ) )}; " );
		for ( var at = 12; at + 8 <= d.Length; )
		{
			var id = Encoding.ASCII.GetString( d, at, 4 );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( d.AsSpan( at + 4 ) );
			sb.Append( $"{id}:{size} " );
			at += 8 + size + ( size & 1 );
		}
		return sb.ToString();
	}

	static void Report( string label, List<Stats> ok )
	{
		if ( ok.Count == 0 ) return;
		var mism = ok.Where( r => r.Declared != r.Decoded && !r.Truncated ).ToList();
		var trunc = ok.Count( r => r.Truncated );
		if ( trunc > 0 ) Console.WriteLine( $"[{label}] truncated prefetch WEMs (partial decode, shorter than declared by design): {trunc}; of those shorter than declared: {ok.Count( r => r.Truncated && r.Decoded < r.Declared )}" );
		Console.WriteLine( $"[{label}] sample count == declared (non-truncated): {ok.Count - trunc - mism.Count}/{ok.Count - trunc}" );
		foreach ( var m in mism.Take( 5 ) ) Console.WriteLine( $"    mismatch {m.Name}: declared {m.Declared} decoded {m.Decoded}" );

		var silent = ok.Count( r => r.Peak == 0 );
		var quiet = ok.Count( r => r.Peak > 0 && r.Peak < 64 );
		var clipFiles = ok.Count( r => r.ClipFraction > 0 );
		var heavyClip = ok.Count( r => r.ClipFraction > 0.001 );
		Console.WriteLine( $"[{label}] all-zero {silent}, peak<64 {quiet}, non-silent {ok.Count - silent - quiet} ({100.0 * ( ok.Count - silent ) / ok.Count:F1}% have any signal); files with clipped samples {clipFiles}, >0.1% clipped {heavyClip}" );

		var live = ok.Where( r => r.Peak >= 64 ).ToList();
		if ( live.Count > 0 )
		{
			var z = live.Select( r => r.Zcr ).OrderBy( x => x ).ToList();
			Console.WriteLine( $"[{label}] ZCR (non-silent) min {z[0]:F3} median {z[z.Count / 2]:F3} p95 {z[(int)( z.Count * 0.95 )]:F3} max {z[^1]:F3}; files with ZCR>0.35: {z.Count( x => x > 0.35 )}" );
			var v = live.Select( r => r.RmsVariation ).OrderBy( x => x ).ToList();
			Console.WriteLine( $"[{label}] RMS variation (CV over 100 ms windows) min {v[0]:F2} median {v[v.Count / 2]:F2} max {v[^1]:F2}; files with CV<0.05: {v.Count( x => x < 0.05 )}" );
		}

		foreach ( var ch in new[] { 4, 6 } )
		{
			var group = ok.Where( r => r.Channels == ch && r.Peak >= 64 ).Take( 4 ).ToList();
			foreach ( var r in group )
				Console.WriteLine( $"[{label}] {ch}ch {r.Name} per-channel ZCR " + string.Join( " ", r.ChannelZcr.Select( x => x.ToString( "F3" ) ) ) + " RMS " + string.Join( " ", r.ChannelRms.Select( x => x.ToString( "F0" ) ) ) );
		}

		Console.WriteLine( $"[{label}] loop info (smpl) present: {ok.Count( r => r.HasLoop )}; channels: " + string.Join( ", ", ok.GroupBy( r => r.Channels ).OrderBy( g => g.Key ).Select( g => $"{g.Key}ch x{g.Count()}" ) ) );
	}
}
