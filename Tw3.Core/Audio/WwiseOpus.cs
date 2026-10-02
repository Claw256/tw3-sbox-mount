using System.Buffers.Binary;
using Concentus.Structs;

namespace Tw3.Audio;

/// <summary>Decoded 16-bit PCM, interleaved.</summary>
public sealed record WwisePcm( short[] Samples, int Channels, int SampleRate, int? LoopStart, int? LoopEnd )
{
	public int FrameCount => Channels == 0 ? 0 : Samples.Length / Channels;
}

/// <summary>
/// Wwise Opus ("OPUS_WEM", RIFF fmt tag 0x3041) decoder, using the vendored Concentus decoder.
///
/// Container, as verified against soundspc.cache:
///   fmt  (size 0x24): WAVEFORMATEX (tag 0x3041, channels, rate, avgBytes, blockAlign 0, bits 0, cbSize 0x12) followed by
///        18 extra bytes: u16 samplesPerPacket (960), u32 channelConfig (low byte channel count, bits 12+ speaker mask),
///        u32 totalSamples (per channel, after pre-skip is removed), u32 packetCount (= seek entries), u16 preSkip (312),
///        u8 version (1), u8 mappingFamily (0 for mono/stereo, 1 for 4/6 channels).
///   hash (16 bytes), [cue/LIST/smpl], seek: packetCount * u16 = byte size of every Opus packet,
///   data: packets back to back with NO framing (sizes come from the seek table). Each packet is a normal Opus
///   multistream packet (all but the last stream self-delimited), 20 ms (960 samples at 48 kHz).
/// Multichannel layouts use the libopus "family 1" stream layout (Vorbis order); the output is remapped to WAV
/// channel order (FL FR FC LFE BL BR for 5.1; FL FR BL BR for quad).
/// </summary>
public static class WwiseOpus
{
	public const ushort FormatTag = 0x3041;

	public static bool IsWwiseOpus( ReadOnlySpan<byte> wem )
	{
		return wem.Length >= 0x16
			&& wem[0] == 'R' && wem[1] == 'I' && wem[2] == 'F' && wem[3] == 'F'
			&& wem[8] == 'W' && wem[9] == 'A' && wem[10] == 'V' && wem[11] == 'E'
			&& wem[12] == 'f' && wem[13] == 'm' && wem[14] == 't' && wem[15] == ' '
			&& BinaryPrimitives.ReadUInt16LittleEndian( wem.Slice( 0x14 ) ) == FormatTag;
	}

	/// <summary>
	/// Decodes a Wwise Opus WEM. With <paramref name="allowTruncated"/>, a WEM whose data chunk is cut short (the prefetch
	/// head stored inside soundbanks, whose RIFF size exceeds the bytes present) yields the packets that are present.
	/// </summary>
	public static WwisePcm Decode( byte[] wem, bool allowTruncated = false )
	{
		ArgumentNullException.ThrowIfNull( wem );
		if ( !IsWwiseOpus( wem ) ) throw new InvalidDataException( "Not a Wwise Opus WEM (RIFF/WAVE with fmt tag 0x3041 expected)." );

		int fmtOffset = -1, fmtSize = 0, seekOffset = -1, seekSize = 0, dataOffset = -1, dataSize = 0, smplOffset = -1, smplSize = 0;

		for ( var at = 12; at + 8 <= wem.Length; )
		{
			var id = BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( at ) );
			var size = (long)BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( at + 4 ) );
			var body = at + 8;
			if ( body + size > wem.Length ) size = wem.Length - body; // tolerate a truncated last chunk

			switch ( id )
			{
				case 0x20746D66: fmtOffset = body; fmtSize = (int)size; break;           // 'fmt '
				case 0x6B656573: seekOffset = body; seekSize = (int)size; break;         // 'seek'
				case 0x61746164: dataOffset = body; dataSize = (int)size; break;         // 'data'
				case 0x6C706D73: smplOffset = body; smplSize = (int)size; break;         // 'smpl'
			}

			at = (int)(body + size + (size & 1));
		}

		if ( fmtOffset < 0 || fmtSize < 16 + 2 + 18 ) throw new InvalidDataException( "Wwise Opus WEM has a missing or short fmt chunk." );
		if ( seekOffset < 0 ) throw new NotSupportedException( "Wwise Opus WEM has no 'seek' chunk; packet sizes cannot be recovered." );
		if ( dataOffset < 0 ) throw new InvalidDataException( "Wwise Opus WEM has no data chunk." );

		var fmt = wem.AsSpan( fmtOffset, fmtSize );
		var channels = (int)BinaryPrimitives.ReadUInt16LittleEndian( fmt.Slice( 2 ) );
		var sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian( fmt.Slice( 4 ) );
		var cbSize = BinaryPrimitives.ReadUInt16LittleEndian( fmt.Slice( 16 ) );
		if ( cbSize < 18 ) throw new NotSupportedException( $"Wwise Opus fmt extra size {cbSize} is not the expected 18." );

		var extra = fmt.Slice( 18 );
		var channelConfig = BinaryPrimitives.ReadUInt32LittleEndian( extra.Slice( 2 ) );
		var totalSamples = BinaryPrimitives.ReadUInt32LittleEndian( extra.Slice( 6 ) );
		var packetCount = BinaryPrimitives.ReadUInt32LittleEndian( extra.Slice( 10 ) );
		var preSkip = BinaryPrimitives.ReadUInt16LittleEndian( extra.Slice( 14 ) );
		var family = extra[17];

		if ( (int)(channelConfig & 0xFF) != channels ) throw new InvalidDataException( $"Channel config {channelConfig:X} disagrees with channel count {channels}." );
		if ( sampleRate != 48000 && sampleRate != 24000 && sampleRate != 16000 && sampleRate != 12000 && sampleRate != 8000 )
			throw new NotSupportedException( $"Unsupported Opus sample rate {sampleRate}." );
		if ( seekSize / 2 != packetCount ) throw new InvalidDataException( $"Seek table has {seekSize / 2} entries but the header declares {packetCount} packets." );

		// Stream layout: libopus mapping family 0 (mono / stereo) or family 1 (Vorbis order), re-ordered to WAV order.
		int streams, coupled;
		byte[] mapping;
		switch ( channels )
		{
			case 1: streams = 1; coupled = 0; mapping = [0]; break;
			case 2: streams = 1; coupled = 1; mapping = [0, 1]; break;
			case 3: streams = 2; coupled = 1; mapping = [0, 1, 2]; break;                  // FL FR FC
			case 4: streams = 2; coupled = 2; mapping = [0, 1, 2, 3]; break;               // FL FR BL BR
			case 6: streams = 4; coupled = 2; mapping = [0, 1, 4, 5, 2, 3]; break;         // FL FR FC LFE BL BR
			default: throw new NotSupportedException( $"Wwise Opus with {channels} channels is not supported." );
		}

		if ( (channels <= 2) != (family == 0) ) throw new NotSupportedException( $"Unexpected Opus mapping family {family} for {channels} channels." );

#pragma warning disable CS0618
		var decoder = new OpusMSDecoder( sampleRate, channels, streams, coupled, mapping );
#pragma warning restore CS0618

		var perPacket = sampleRate / 50; // 20 ms
		var output = new short[(long)packetCount * perPacket * channels];
		var frame = new short[5760 * channels];
		var written = 0; // in samples (all channels)
		var offset = dataOffset;
		var dataEnd = dataOffset + dataSize;

		for ( var i = 0; i < packetCount; i++ )
		{
			var size = BinaryPrimitives.ReadUInt16LittleEndian( wem.AsSpan( seekOffset + i * 2 ) );
			if ( offset + size > dataEnd )
			{
				if ( allowTruncated ) break;
				throw new InvalidDataException( $"Packet {i} runs past the end of the data chunk." );
			}

			int frames;
			if ( size == 0 )
			{
				frames = perPacket;
				Array.Clear( frame, 0, perPacket * channels );
			}
			else
			{
				try
				{
					frames = decoder.DecodeMultistream( new ReadOnlySpan<byte>( wem, offset, size ), frame, 5760, false );
				}
				catch ( Concentus.OpusException ex )
				{
					throw new InvalidDataException( $"Opus packet {i} ({size} bytes) failed to decode: {ex.Message}", ex );
				}

				if ( frames < 0 ) throw new InvalidDataException( $"Opus packet {i} ({size} bytes) failed to decode (error {frames})." );
			}

			if ( (long)written + frames * channels > output.Length )
				Array.Resize( ref output, (int)Math.Min( int.MaxValue, (long)output.Length * 2 + frames * channels ) );

			Array.Copy( frame, 0, output, written, frames * channels );
			written += frames * channels;
			offset += size;
		}

		var skip = (int)Math.Min( (long)preSkip * channels, written );
		var wanted = (int)Math.Min( (long)totalSamples * channels, written - skip );
		var samples = new short[wanted];
		Array.Copy( output, skip, samples, 0, wanted );

		int? loopStart = null, loopEnd = null;
		if ( smplOffset >= 0 && smplSize >= 36 + 24 )
		{
			var smpl = wem.AsSpan( smplOffset, smplSize );
			if ( BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 28 ) ) > 0 )
			{
				loopStart = (int)BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 36 + 8 ) );
				loopEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian( smpl.Slice( 36 + 12 ) );
			}
		}

		return new WwisePcm( samples, channels, sampleRate, loopStart, loopEnd );
	}
}
