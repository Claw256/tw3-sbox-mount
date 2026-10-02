using Tw3.Archive;
using Tw3.Audio;

/// <summary>Dev commands for the Wwise PTADPCM (fmt tag 0x8311) decoder.</summary>
static class PtadpcmDebug
{
	static IEnumerable<(string Bank, BankWem Wem, byte[] Data)> Embedded( SoundCache cache )
	{
		foreach ( var bank in cache.Entries.Where( e => e.Name.EndsWith( ".bnk" ) ) )
		{
			var wems = WwiseBank.ReadIndex( cache, bank );
			if ( wems.Count == 0 ) continue;
			var bytes = cache.Read( bank );
			foreach ( var w in wems )
			{
				if ( w.Size < 0x16 || w.Offset + w.Size > bytes.Length ) continue;
				var span = bytes.AsSpan( w.Offset, w.Size );
				if ( !WwisePtadpcm.IsPtadpcm( span ) ) continue;
				yield return (bank.Name, w, span.ToArray());
			}
		}
	}

	public static int Dump( string cachePath, int count )
	{
		using var cache = SoundCache.Open( cachePath );
		var n = 0;
		foreach ( var (bank, w, data) in Embedded( cache ) )
		{
			Console.WriteLine( $"== {bank} / {w.Id}: {data.Length} bytes" );
			for ( var at = 12; at + 8 <= data.Length; )
			{
				var id = System.Text.Encoding.ASCII.GetString( data, at, 4 );
				var size = BitConverter.ToUInt32( data, at + 4 );
				var len = (int)Math.Min( size, (uint)(data.Length - at - 8) );
				Console.WriteLine( $"  chunk '{id}' at 0x{at:X} size {size} (0x{size:X})" );
				if ( id == "fmt " || id == "data" ) Console.WriteLine( "    " + BitConverter.ToString( data, at + 8, Math.Min( len, id == "fmt " ? 64 : 48 ) ) );
				at += 8 + len + (len & 1);
			}
			if ( ++n >= count ) break;
		}
		return 0;
	}

	public static int Scan( string cachePath )
	{
		using var cache = SoundCache.Open( cachePath );
		int total = 0, ok = 0, failed = 0, countEq = 0, countDiff = 0;
		var failures = new Dictionary<string, int>();
		foreach ( var (bank, w, data) in Embedded( cache ) )
		{
			total++;
			try
			{
				var pcm = WwisePtadpcm.Decode( data );
				ok++;
				var declared = WwisePtadpcm.DeclaredFrames( data );
				var eq = declared == pcm.FrameCount;
				if ( eq ) countEq++; else countDiff++;

				var s = pcm.Samples;
				long clipped = 0, silent = 0, zc = 0; double sum = 0; int peak = 0;
				for ( var i = 0; i < s.Length; i++ )
				{
					var v = s[i];
					if ( v == short.MaxValue || v == short.MinValue ) clipped++;
					if ( Math.Abs( (int)v ) < 8 ) silent++;
					peak = Math.Max( peak, Math.Abs( (int)v ) );
					sum += (double)v * v;
					if ( i >= pcm.Channels && (s[i - pcm.Channels] < 0) != (v < 0) ) zc++;
				}

				// RMS in ~0.25 s windows (channel 0 and 1 mixed).
				var win = Math.Max( 1, pcm.SampleRate / 4 ) * pcm.Channels;
				var rms = new List<double>();
				for ( var at = 0; at + win <= s.Length; at += win )
				{
					double e = 0;
					for ( var i = at; i < at + win; i++ ) e += (double)s[i] * s[i];
					rms.Add( Math.Sqrt( e / win ) );
				}
				if ( rms.Count == 0 && s.Length > 0 ) rms.Add( Math.Sqrt( sum / s.Length ) );
				var rmsMin = rms.Count > 0 ? rms.Min() : 0;
				var rmsMax = rms.Count > 0 ? rms.Max() : 0;
				var zcr = s.Length > 0 ? zc / (double)s.Length : 0;

				if ( total <= 12 || !eq || clipped > s.Length / 100 )
					Console.WriteLine( $"  {bank}/{w.Id}: {pcm.Channels}ch {pcm.SampleRate}Hz frames {pcm.FrameCount} (declared {declared}{(eq ? "" : " MISMATCH")}) peak {peak} rms {Math.Sqrt( sum / Math.Max( 1, s.Length ) ):0} clip {clipped} silent {100.0 * silent / Math.Max( 1, s.Length ):0}% zcr {zcr:0.000} rms[min..max/{rms.Count}w] {rmsMin:0}..{rmsMax:0} loop {pcm.LoopStart}-{pcm.LoopEnd}" );
				// Frame-boundary continuity: mean |delta| across 64-frame boundaries vs. inside frames (about 1 if the stream is smooth across frames).
				double inD = 0, bdD = 0; long inN = 0, bdN = 0, same = 0;
				for ( var f = 1; f < pcm.FrameCount; f++ )
				{
					var d = Math.Abs( s[f * pcm.Channels] - s[(f - 1) * pcm.Channels] );
					if ( f % 64 == 0 ) { bdD += d; bdN++; } else { inD += d; inN++; }
				}
				if ( pcm.Channels == 2 ) for ( var f = 0; f < pcm.FrameCount; f++ ) if ( s[f * 2] == s[f * 2 + 1] ) same++;
				allBoundary.Add( bdN > 0 && inD > 0 ? (bdD / bdN) / (inD / inN) : 1 );
				allSame.Add( pcm.FrameCount > 0 ? 100.0 * same / pcm.FrameCount : 0 );
				rates.Add( $"{pcm.SampleRate}Hz/{pcm.Channels}ch/{bank}" );
				allZcr.Add( zcr ); allSilent.Add( 100.0 * silent / Math.Max( 1, s.Length ) ); allClip.Add( clipped / (double)Math.Max( 1, s.Length ) );
				allPeak.Add( peak ); allRmsRatio.Add( rmsMin > 0 ? rmsMax / rmsMin : double.PositiveInfinity );
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or NotSupportedException )
			{
				failed++;
				failures[ex.Message] = failures.GetValueOrDefault( ex.Message ) + 1;
			}
		}

		Console.WriteLine( $"PTADPCM files: {total}; decoded OK {ok}, failed {failed}; frame count == declared: {countEq}, differs: {countDiff}" );
		foreach ( var (k, n) in failures ) Console.WriteLine( $"  failure x{n}: {k}" );
		if ( allZcr.Count > 0 )
		{
			Console.WriteLine( "  formats: " + string.Join( ", ", rates.GroupBy( r => r ).Select( g => $"{g.Key} x{g.Count()}" ) ) );
			Console.WriteLine( $"  boundary/in-frame mean |delta| ratio: min {allBoundary.Min():0.00} median {Median( allBoundary ):0.00} max {allBoundary.Max():0.00}; L==R frames %: min {allSame.Min():0} median {Median( allSame ):0} max {allSame.Max():0}" );
			Console.WriteLine( $"  zero-crossing rate: min {allZcr.Min():0.000} median {Median( allZcr ):0.000} max {allZcr.Max():0.000} (white noise ~0.5)" );
			Console.WriteLine( $"  silent(|s|<8) %: min {allSilent.Min():0} median {Median( allSilent ):0} max {allSilent.Max():0}; clipped fraction max {allClip.Max():0.0000}; peak min {allPeak.Min():0} median {Median( allPeak ):0}" );
			Console.WriteLine( $"  RMS max/min over 0.25 s windows: median {Median( allRmsRatio.Where( double.IsFinite ).ToList() ):0.0}; files with window ratio > 3: {allRmsRatio.Count( r => r > 3 )}" );
		}
		return failed == 0 ? 0 : 1;
	}

	static readonly List<double> allBoundary = [], allSame = [];
	static readonly List<string> rates = [];
	static readonly List<double> allZcr = [], allSilent = [], allClip = [], allPeak = [], allRmsRatio = [];

	static double Median( List<double> v ) { if ( v.Count == 0 ) return 0; var s = v.OrderBy( x => x ).ToList(); return s[s.Count / 2]; }

	public static int Wav( string cachePath, string bankName, string wemId, string outPath )
	{
		using var cache = SoundCache.Open( cachePath );
		foreach ( var (bank, w, data) in Embedded( cache ) )
		{
			if ( !bank.Contains( bankName, StringComparison.OrdinalIgnoreCase ) || w.Id.ToString() != wemId ) continue;
			var pcm = WwisePtadpcm.Decode( data );
			using var fs = File.Create( outPath );
			using var bw = new BinaryWriter( fs );
			var bytes = pcm.Samples.Length * 2;
			bw.Write( "RIFF"u8 ); bw.Write( 36 + bytes ); bw.Write( "WAVEfmt "u8 ); bw.Write( 16 ); bw.Write( (short)1 ); bw.Write( (short)pcm.Channels );
			bw.Write( pcm.SampleRate ); bw.Write( pcm.SampleRate * pcm.Channels * 2 ); bw.Write( (short)(pcm.Channels * 2) ); bw.Write( (short)16 );
			bw.Write( "data"u8 ); bw.Write( bytes );
			foreach ( var s in pcm.Samples ) bw.Write( s );
			Console.WriteLine( $"{bank}/{w.Id}: wrote {pcm.FrameCount} frames, {pcm.Channels}ch {pcm.SampleRate}Hz -> {outPath}" );
			return 0;
		}
		Console.WriteLine( "not found (or not PTADPCM)" );
		return 1;
	}
}
