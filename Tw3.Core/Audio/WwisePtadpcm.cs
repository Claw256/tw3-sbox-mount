using System.Buffers.Binary;

namespace Tw3.Audio;

/// <summary>
/// Wwise "PTADPCM" (Platinum ADPCM, RIFF fmt tag 0x8311, Wwise 2019.1+) decoder. Ported from vgmstream
/// (src/coding/ptadpcm_decoder.c, src/meta/wwise.c) and confirmed against soundspc.cache.
///
/// Container: fmt (size 0x18): WAVEFORMATEX (tag 0x8311, channels, rate, avgBytes, blockAlign, bits 4, cbSize 6) + 6 extra bytes
/// (u32 channel config, u16 0); blockAlign = frameSize * channels with frameSize 0x24 or 0x104. There is no sample-count field;
/// the count is (dataSize / blockAlign) * samplesPerFrame. data: blocks of one frame per channel, channel 0 first.
/// Frame: s16 hist2, s16 hist1, u8 stepIndex, then (frameSize - 5) bytes of nibbles, LOW nibble first. The two history
/// values are the first two output samples; every nibble yields one more sample:
///   (step, index) = table[index][nibble]; sample = clamp16( step + 2*hist1 - hist2 ).
/// Samples per frame = 2 + (frameSize - 5) * 2 (64 for 0x24, 512 for 0x104). Each frame is self-contained.
/// </summary>
public static class WwisePtadpcm
{
	public const ushort FormatTag = 0x8311;

	// [index 0..11][nibble 0..15] = (step, next index); index 12 (the clamp limit) is all zeros.
	static readonly short[] Table =
	[
		-14, 2,  -10, 2,  -7, 1,  -5, 1,   -3, 0,   -2, 0,   -1, 0,   0, 0,
		0, 0,  1, 0,  2, 0,  3, 0,   5, 1,   7, 1,   10, 2,   14, 2,
		-28, 3,  -20, 3,  -14, 2,  -10, 2,   -7, 1,   -5, 1,   -3, 1,   -1, 0,
		1, 0,  3, 1,  5, 1,  7, 1,   10, 2,   14, 2,   20, 3,   28, 3,
		-56, 4,  -40, 4,  -28, 3,  -20, 3,   -14, 2,   -10, 2,   -6, 2,   -2, 1,
		2, 1,  6, 2,  10, 2,  14, 2,   20, 3,   28, 3,   40, 4,   56, 4,
		-112, 5,  -80, 5,  -56, 4,  -40, 4,   -28, 3,   -20, 3,   -12, 3,   -4, 2,
		4, 2,  12, 3,  20, 3,  28, 3,   40, 4,   56, 4,   80, 5,   112, 5,
		-224, 6,  -160, 6,  -112, 5,  -80, 5,   -56, 4,   -40, 4,   -24, 4,   -8, 3,
		8, 3,  24, 4,  40, 4,  56, 4,   80, 5,   112, 5,   160, 6,   224, 6,
		-448, 7,  -320, 7,  -224, 6,  -160, 6,   -112, 5,   -80, 5,   -48, 5,   -16, 4,
		16, 4,  48, 5,  80, 5,  112, 5,   160, 6,   224, 6,   320, 7,   448, 7,
		-896, 8,  -640, 8,  -448, 7,  -320, 7,   -224, 6,   -160, 6,   -96, 6,   -32, 5,
		32, 5,  96, 6,  160, 6,  224, 6,   320, 7,   448, 7,   640, 8,   896, 8,
		-1792, 9,  -1280, 9,  -896, 8,  -640, 8,   -448, 7,   -320, 7,   -192, 7,   -64, 6,
		64, 6,  192, 7,  320, 7,  448, 7,   640, 8,   896, 8,   1280, 9,   1792, 9,
		-3584, 10,  -2560, 10,  -1792, 9,  -1280, 9,   -896, 8,   -640, 8,   -384, 8,   -128, 7,
		128, 7,  384, 8,  640, 8,  896, 8,   1280, 9,   1792, 9,   2560, 10,   3584, 10,
		-7168, 11,  -5120, 11,  -3584, 10,  -2560, 10,   -1792, 9,   -1280, 9,   -768, 9,   -256, 8,
		256, 8,  768, 9,  1280, 9,  1792, 9,   2560, 10,   3584, 10,   5120, 11,   7168, 11,
		-14336, 11,  -10240, 11,  -7168, 11,  -5120, 11,   -3584, 10,   -2560, 10,   -1536, 10,   -512, 9,
		512, 9,  1536, 10,  2560, 10,  3584, 10,   5120, 11,   7168, 11,   10240, 11,   14336, 11,
		-28672, 11,  -20480, 11,  -14336, 11,  -10240, 11,   -7168, 11,   -5120, 11,   -3072, 11,   -1024, 10,
		1024, 10,  3072, 11,  5120, 11,  7168, 11,   10240, 11,   14336, 11,   20480, 11,   28672, 11,
	];

	public static bool IsPtadpcm( ReadOnlySpan<byte> wem )
	{
		return wem.Length >= 0x16
			&& wem[0] == 'R' && wem[1] == 'I' && wem[2] == 'F' && wem[3] == 'F'
			&& wem[8] == 'W' && wem[9] == 'A' && wem[10] == 'V' && wem[11] == 'E'
			&& wem[12] == 'f' && wem[13] == 'm' && wem[14] == 't' && wem[15] == ' '
			&& BinaryPrimitives.ReadUInt16LittleEndian( wem.Slice( 0x14 ) ) == FormatTag;
	}

	/// <summary>Frames (samples per channel) implied by the data chunk size (whole blocks only), or -1 if the header is unusable.</summary>
	public static int DeclaredFrames( byte[] wem )
	{
		try
		{
			Parse( wem, true, out var channels, out _, out var frameSize, out _, out var dataSize, out _ );
			return (int)((long)(dataSize / (frameSize * channels)) * SamplesPerFrame( frameSize ));
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or NotSupportedException )
		{
			return -1;
		}
	}

	static int SamplesPerFrame( int frameSize ) => 2 + (frameSize - 5) * 2;

	static void Parse( byte[] wem, bool allowTruncated, out int channels, out int sampleRate, out int frameSize, out int dataOffset, out int dataSize, out int smplOffset )
	{
		ArgumentNullException.ThrowIfNull( wem );
		if ( !IsPtadpcm( wem ) ) throw new InvalidDataException( "Not a Wwise PTADPCM WEM (RIFF/WAVE with fmt tag 0x8311 expected)." );

		int fmtOffset = -1, fmtSize = 0, smplSize = 0;
		dataOffset = -1; dataSize = 0; smplOffset = -1;
		var truncated = false;

		for ( var at = 12; at + 8 <= wem.Length; )
		{
			var id = BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( at ) );
			var size = (long)BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( at + 4 ) );
			var body = at + 8;
			if ( body + size > wem.Length ) { size = wem.Length - body; if ( id == 0x61746164 ) truncated = true; }

			switch ( id )
			{
				case 0x20746D66: fmtOffset = body; fmtSize = (int)size; break;           // 'fmt '
				case 0x61746164: dataOffset = body; dataSize = (int)size; break;         // 'data'
				case 0x6C706D73: smplOffset = body; smplSize = (int)size; break;         // 'smpl'
			}

			at = (int)(body + size + (size & 1));
		}

		if ( fmtOffset < 0 || fmtSize < 16 ) throw new InvalidDataException( "Wwise PTADPCM WEM has a missing or short fmt chunk." );
		if ( dataOffset < 0 ) throw new InvalidDataException( "Wwise PTADPCM WEM has no data chunk." );
		if ( smplSize < 36 + 24 ) smplOffset = -1;
		if ( truncated && !allowTruncated ) throw new InvalidDataException( "Wwise PTADPCM data chunk runs past the end of the file." );

		var fmt = wem.AsSpan( fmtOffset, fmtSize );
		channels = BinaryPrimitives.ReadUInt16LittleEndian( fmt.Slice( 2 ) );
		sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian( fmt.Slice( 4 ) );
		var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian( fmt.Slice( 12 ) );
		var bits = BinaryPrimitives.ReadUInt16LittleEndian( fmt.Slice( 14 ) );

		if ( channels < 1 || channels > 8 ) throw new NotSupportedException( $"Unsupported PTADPCM channel count {channels}." );
		if ( bits != 4 ) throw new NotSupportedException( $"PTADPCM expects 4 bits per sample, found {bits}." );
		if ( blockAlign != 0x24 * channels && blockAlign != 0x104 * channels )
			throw new NotSupportedException( $"PTADPCM block size {blockAlign} is not 0x24 or 0x104 per channel ({channels} ch)." );
		if ( sampleRate <= 0 ) throw new InvalidDataException( "PTADPCM sample rate is zero." );
		frameSize = blockAlign / channels;
	}

	/// <summary>
	/// Decodes a Wwise PTADPCM WEM. Output length is exactly (dataSize / blockAlign) whole blocks; a trailing partial block is ignored
	/// (as vgmstream does). With <paramref name="allowTruncated"/>, a data chunk cut short (soundbank prefetch heads) is accepted.
	/// </summary>
	public static WwisePcm Decode( byte[] wem, bool allowTruncated = false )
	{
		Parse( wem, allowTruncated, out var channels, out var sampleRate, out var frameSize, out var dataOffset, out var dataSize, out var smplOffset );

		var blockSize = frameSize * channels;
		var blocks = dataSize / blockSize;
		var perFrame = SamplesPerFrame( frameSize );
		var samples = new short[(long)blocks * perFrame * channels];

		for ( var b = 0; b < blocks; b++ )
		{
			for ( var c = 0; c < channels; c++ )
			{
				var frame = wem.AsSpan( dataOffset + b * blockSize + c * frameSize, frameSize );
				var hist2 = BinaryPrimitives.ReadInt16LittleEndian( frame );
				var hist1 = BinaryPrimitives.ReadInt16LittleEndian( frame.Slice( 2 ) );
				int index = frame[4];
				if ( index > 12 ) index = 12;

				var o = b * perFrame * channels + c;
				samples[o] = hist2; o += channels;
				samples[o] = hist1; o += channels;

				for ( var i = 0; i < perFrame - 2; i++ )
				{
					var nibbles = frame[5 + (i >> 1)];
					var nibble = (i & 1) == 0 ? nibbles & 0xF : nibbles >> 4;
					var t = (index * 16 + nibble) * 2;
					var sample = Math.Clamp( Table[t] + 2 * hist1 - hist2, short.MinValue, short.MaxValue );
					index = Table[t + 1];
					samples[o] = (short)sample; o += channels;
					hist2 = hist1;
					hist1 = (short)sample;
				}
			}
		}

		int? loopStart = null, loopEnd = null;
		if ( smplOffset >= 0 )
		{
			var smpl = wem.AsSpan( smplOffset );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 28 ) ) > 0 )
			{
				loopStart = (int)BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 36 + 8 ) );
				loopEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 36 + 12 ) );
			}
		}

		return new WwisePcm( samples, channels, sampleRate, loopStart, loopEnd );
	}
}
