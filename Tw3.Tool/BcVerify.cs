using System.Buffers.Binary;
using System.Diagnostics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>Checks the software BC decoders against ffmpeg's DDS decoder on real texture data.</summary>
static class BcVerify
{
	public static int Run( string cachePath, string needle, string ffmpegPath )
	{
		using var cache = TextureCache.Open( cachePath );
		var e = cache.Entries.First( x => x.Name.Contains( needle, StringComparison.OrdinalIgnoreCase ) );
		if ( !BcDecoder.TryGetKind( e.FormatByte, out var kind ) ) { Console.Error.WriteLine( "not a BC1-BC5 texture" ); return 2; }

		var data = cache.ReadPixels( e );
		int w = e.Width, h = e.Height;
		var size = TextureLayout.MipSize( e.FormatByte, w, h );
		var block = data.AsSpan( 0, size ).ToArray(); // mip 0 of the first slice/face in either layout

		// Legacy DDS: 128-byte header with a FOURCC of DXT1/DXT3/DXT5 (BC4/BC5 use ATI1/ATI2).
		var fourCc = kind switch { BcDecoder.Kind.Bc1 => "DXT1", BcDecoder.Kind.Bc2 => "DXT3", BcDecoder.Kind.Bc3 => "DXT5", BcDecoder.Kind.Bc4 => "ATI1", _ => "ATI2" };
		var dds = new byte[128 + block.Length];
		"DDS "u8.CopyTo( dds );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 4 ), 124 );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 8 ), 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000 );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 12 ), (uint)h );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 16 ), (uint)w );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 20 ), (uint)block.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 76 ), 32 );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 80 ), 0x4 );
		System.Text.Encoding.ASCII.GetBytes( fourCc ).CopyTo( dds, 84 );
		BinaryPrimitives.WriteUInt32LittleEndian( dds.AsSpan( 108 ), 0x1000 );
		block.CopyTo( dds, 128 );

		var temp = Path.Combine( Path.GetTempPath(), "tw3_bcverify" );
		Directory.CreateDirectory( temp );
		var ddsPath = Path.Combine( temp, "face.dds" );
		var rawPath = Path.Combine( temp, "face.rgba" );
		File.WriteAllBytes( ddsPath, dds );
		File.Delete( rawPath );

		var psi = new ProcessStartInfo( ffmpegPath, $"-v error -y -i \"{ddsPath}\" -f rawvideo -pix_fmt rgba \"{rawPath}\"" ) { RedirectStandardError = true, UseShellExecute = false };
		using ( var p = Process.Start( psi )! )
		{
			var err = p.StandardError.ReadToEnd();
			p.WaitForExit();
			if ( p.ExitCode != 0 || !File.Exists( rawPath ) ) { Console.Error.WriteLine( $"ffmpeg failed: {err}" ); return 3; }
		}

		var reference = File.ReadAllBytes( rawPath );
		var mine = BcDecoder.Decode( kind, w, h, block );
		if ( reference.Length != mine.Length ) { Console.Error.WriteLine( $"size mismatch: ffmpeg {reference.Length}, mine {mine.Length}" ); return 4; }

		long exact = 0, off1 = 0, bigger = 0;
		var maxDiff = 0;
		for ( var i = 0; i < mine.Length; i++ )
		{
			var d = Math.Abs( mine[i] - reference[i] );
			if ( d == 0 ) exact++; else if ( d <= 1 ) off1++; else bigger++;
			maxDiff = Math.Max( maxDiff, d );
		}

		Console.WriteLine( $"{e.Name} {kind} {w}x{h}: {mine.Length / 4} pixels; bytes exact {100.0 * exact / mine.Length:0.00}%, off by 1: {100.0 * off1 / mine.Length:0.00}%, off by more: {100.0 * bigger / mine.Length:0.00}%, max diff {maxDiff}" );
		return bigger == 0 ? 0 : 1;
	}
}
