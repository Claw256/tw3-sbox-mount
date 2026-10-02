using System.Buffers.Binary;
using System.Text;

namespace Tw3.Audio;

public sealed record WemVorbisInfo( int Channels, int SampleRate, long SampleCount, int? LoopStart, int? LoopEnd );

/// <summary>
/// Converts Wwise Vorbis audio (RIFF "WAVE" with format tag 0xFFFF) into a standard Ogg Vorbis stream.
/// Wwise strips the Vorbis setup header (codebooks are replaced by ids into a shared library, floors and residues are
/// repacked) and, in some files, the packet type and window-shape bits from every audio packet. This rebuilds both.
/// The method follows the open-source ww2ogg tool (BSD-3-Clause, Copyright (c) 2002 Xiph.org Foundation,
/// 2009-2016 Adam Gashlin). Unlike ww2ogg it also writes real granule positions, so no separate fix-up pass is needed.
/// Supported: little-endian RIFF, external codebooks, stripped setup headers (what the PC game ships).
/// </summary>
public static class WwiseVorbis
{
	sealed class Packet
	{
		public int PayloadOffset;
		public int Size;
		public int NextOffset;
	}

	public static bool IsWwiseVorbis( ReadOnlySpan<byte> wem ) =>
		wem.Length > 0x16 && wem[..4].SequenceEqual( "RIFF"u8 ) && wem[8..12].SequenceEqual( "WAVE"u8 )
		&& BinaryPrimitives.ReadUInt16LittleEndian( wem[0x14..] ) == 0xFFFF;

	public static byte[] ToOgg( byte[] wem, CodebookLibrary codebooks, out WemVorbisInfo info )
	{
		if ( wem.Length < 12 || !wem.AsSpan( 0, 4 ).SequenceEqual( "RIFF"u8 ) || !wem.AsSpan( 8, 4 ).SequenceEqual( "WAVE"u8 ) )
			throw new InvalidDataException( "Not a little-endian RIFF WAVE" );

		ushort U16( int at ) => BinaryPrimitives.ReadUInt16LittleEndian( wem.AsSpan( at ) );
		uint U32( int at ) => BinaryPrimitives.ReadUInt32LittleEndian( wem.AsSpan( at ) );

		// ---- chunks ----
		int fmtOffset = -1, fmtSize = -1, smplOffset = -1, vorbOffset = -1, vorbSize = -1, dataOffset = -1, dataSize = -1;
		var riffEnd = (int)Math.Min( (long)U32( 4 ) + 8, wem.Length );

		for ( var at = 12; at + 8 <= riffEnd; )
		{
			var type = Encoding.ASCII.GetString( wem, at, 4 );
			var size = (int)U32( at + 4 );
			var body = at + 8;

			switch ( type )
			{
				case "fmt ": fmtOffset = body; fmtSize = size; break;
				case "smpl": smplOffset = body; break;
				case "vorb": vorbOffset = body; vorbSize = size; break;
				case "data": dataOffset = body; dataSize = Math.Min( size, wem.Length - body ); break;
			}

			at = body + size;
		}

		if ( fmtOffset < 0 || dataOffset < 0 )
			throw new InvalidDataException( "Missing fmt or data chunk" );

		if ( vorbOffset < 0 )
		{
			if ( fmtSize != 0x42 )
				throw new InvalidDataException( "Expected a 0x42-byte fmt chunk when there is no vorb chunk" );

			// The vorb data is folded into the fmt chunk.
			vorbOffset = fmtOffset + 0x18;
			vorbSize = -1;
		}
		else if ( vorbSize is not (0x28 or 0x2A or 0x2C or 0x32 or 0x34) )
		{
			throw new InvalidDataException( $"Unexpected vorb chunk size {vorbSize}" );
		}

		// ---- fmt ----
		if ( U16( fmtOffset ) != 0xFFFF )
			throw new InvalidDataException( "Not Wwise Vorbis (format tag isn't 0xFFFF)" );

		var channels = U16( fmtOffset + 2 );
		var sampleRate = (int)U32( fmtOffset + 4 );
		var avgBytesPerSecond = U32( fmtOffset + 8 );

		// ---- loop points ----
		int? loopStart = null, loopEnd = null;
		var sampleCount = U32( vorbOffset );

		if ( smplOffset >= 0 && U32( smplOffset + 0x1C ) == 1 )
		{
			var start = (int)U32( smplOffset + 0x2C );
			var end = (int)U32( smplOffset + 0x30 );
			end = end == 0 ? (int)sampleCount : end + 1;
			if ( start < sampleCount && end <= sampleCount && start <= end )
			{
				loopStart = start;
				loopEnd = end;
			}
		}

		// ---- vorb ----
		bool noGranule, modPackets = false;
		int setupPacketOffset, firstAudioPacketOffset, blocksize0Pow, blocksize1Pow;

		switch ( vorbSize )
		{
			case 0x28:
			case 0x2C:
				throw new NotSupportedException( "Old-style Wwise Vorbis (full header triad) isn't supported" );

			case -1:
			case 0x2A:
			{
				noGranule = true;
				var modSignal = U32( vorbOffset + 4 );
				// 0x4A, 0x4B, 0x69 and 0x70 mean standard packets; anything else (0xD9, 0xCB, 0xBC, 0xB2 seen) means modified ones.
				modPackets = modSignal is not (0x4A or 0x4B or 0x69 or 0x70);
				setupPacketOffset = (int)U32( vorbOffset + 0x10 );
				firstAudioPacketOffset = (int)U32( vorbOffset + 0x14 );
				blocksize0Pow = wem[vorbOffset + 0x28];
				blocksize1Pow = wem[vorbOffset + 0x29];
				break;
			}

			default: // 0x32, 0x34
				noGranule = false;
				setupPacketOffset = (int)U32( vorbOffset + 0x18 );
				firstAudioPacketOffset = (int)U32( vorbOffset + 0x1C );
				blocksize0Pow = wem[vorbOffset + 0x30];
				blocksize1Pow = wem[vorbOffset + 0x31];
				break;
		}

		info = new WemVorbisInfo( channels, sampleRate, sampleCount, loopStart, loopEnd );

		// Packet framing: u16 size, then (unless noGranule) a u32 granule.
		var headerSize = noGranule ? 2 : 6;
		Packet ReadPacket( int at )
		{
			if ( at + headerSize > dataOffset + dataSize )
				throw new InvalidDataException( "Packet header truncated" );

			var size = U16( at );
			var payload = at + headerSize;
			return new Packet { PayloadOffset = payload, Size = size, NextOffset = payload + size };
		}

		var ogg = new OggWriter();

		// ---- identification header ----
		{
			var w = new BitWriter();
			w.Write( 1, 8 );
			WriteVorbisString( w );
			w.Write( 0, 32 ); // version
			w.Write( (uint)channels, 8 );
			w.Write( (uint)sampleRate, 32 );
			w.Write( 0, 32 ); // bitrate max
			w.Write( avgBytesPerSecond * 8, 32 ); // nominal
			w.Write( 0, 32 ); // min
			w.Write( (uint)blocksize0Pow, 4 );
			w.Write( (uint)blocksize1Pow, 4 );
			w.Write( 1, 1 ); // framing
			ogg.WritePacket( w.ToArray(), 0, first: true, last: false );
		}

		// ---- comment header ----
		{
			var w = new BitWriter();
			w.Write( 3, 8 );
			WriteVorbisString( w );

			var vendor = Encoding.ASCII.GetBytes( "converted from Audiokinetic Wwise by Tw3 (after ww2ogg)" );
			w.Write( (uint)vendor.Length, 32 );
			foreach ( var b in vendor ) w.Write( b, 8 );

			if ( loopStart is null )
			{
				w.Write( 0, 32 );
			}
			else
			{
				w.Write( 2, 32 );
				foreach ( var comment in new[] { $"LoopStart={loopStart}", $"LoopEnd={loopEnd}" } )
				{
					var bytes = Encoding.ASCII.GetBytes( comment );
					w.Write( (uint)bytes.Length, 32 );
					foreach ( var b in bytes ) w.Write( b, 8 );
				}
			}

			w.Write( 1, 1 ); // framing
			ogg.WritePacket( w.ToArray(), 0, first: false, last: false );
		}

		// ---- setup header ----
		bool[] modeBlockflag;
		int modeBits;
		{
			var setup = ReadPacket( dataOffset + setupPacketOffset );
			var input = new BitReader( wem, setup.PayloadOffset, setup.Size );
			var w = new BitWriter();

			w.Write( 5, 8 );
			WriteVorbisString( w );

			var codebookCountLess1 = input.Read( 8 );
			var codebookCount = (int)codebookCountLess1 + 1;
			w.Write( codebookCountLess1, 8 );

			for ( var i = 0; i < codebookCount; i++ )
				codebooks.Rebuild( (int)input.Read( 10 ), w );

			// Time domain transforms (a placeholder): one, with value 0.
			w.Write( 0, 6 );
			w.Write( 0, 16 );

			// Floors: always type 1.
			var floorCountLess1 = input.Read( 6 );
			var floorCount = (int)floorCountLess1 + 1;
			w.Write( floorCountLess1, 6 );

			for ( var i = 0; i < floorCount; i++ )
			{
				w.Write( 1, 16 );

				var partitions = (int)input.Read( 5 );
				w.Write( (uint)partitions, 5 );

				var partitionClass = new int[partitions];
				var maximumClass = 0;
				for ( var j = 0; j < partitions; j++ )
				{
					partitionClass[j] = (int)input.Read( 4 );
					w.Write( (uint)partitionClass[j], 4 );
					maximumClass = Math.Max( maximumClass, partitionClass[j] );
				}

				var classDimensions = new int[maximumClass + 1];
				for ( var j = 0; j <= maximumClass; j++ )
				{
					var dimsLess1 = input.Read( 3 );
					w.Write( dimsLess1, 3 );
					classDimensions[j] = (int)dimsLess1 + 1;

					var subclasses = input.Read( 2 );
					w.Write( subclasses, 2 );

					if ( subclasses != 0 )
					{
						var masterbook = input.Read( 8 );
						w.Write( masterbook, 8 );
						if ( masterbook >= codebookCount )
							throw new InvalidDataException( "Invalid floor1 masterbook" );
					}

					for ( var k = 0; k < (1 << (int)subclasses); k++ )
					{
						var bookPlus1 = input.Read( 8 );
						w.Write( bookPlus1, 8 );
						if ( (int)bookPlus1 - 1 >= codebookCount )
							throw new InvalidDataException( "Invalid floor1 subclass book" );
					}
				}

				w.Write( input.Read( 2 ), 2 ); // multiplier - 1

				var rangeBits = (int)input.Read( 4 );
				w.Write( (uint)rangeBits, 4 );

				for ( var j = 0; j < partitions; j++ )
				for ( var k = 0; k < classDimensions[partitionClass[j]]; k++ )
					w.Write( input.Read( rangeBits ), rangeBits );
			}

			// Residues
			var residueCountLess1 = input.Read( 6 );
			var residueCount = (int)residueCountLess1 + 1;
			w.Write( residueCountLess1, 6 );

			for ( var i = 0; i < residueCount; i++ )
			{
				var residueType = input.Read( 2 );
				w.Write( residueType, 16 );
				if ( residueType > 2 )
					throw new InvalidDataException( "Invalid residue type" );

				w.Write( input.Read( 24 ), 24 ); // begin
				w.Write( input.Read( 24 ), 24 ); // end
				w.Write( input.Read( 24 ), 24 ); // partition size - 1

				var classificationsLess1 = input.Read( 6 );
				var classifications = (int)classificationsLess1 + 1;
				w.Write( classificationsLess1, 6 );

				var classbook = input.Read( 8 );
				w.Write( classbook, 8 );
				if ( classbook >= codebookCount )
					throw new InvalidDataException( "Invalid residue classbook" );

				var cascade = new int[classifications];
				for ( var j = 0; j < classifications; j++ )
				{
					var low = input.Read( 3 );
					w.Write( low, 3 );

					uint high = 0;
					var flag = input.Read( 1 );
					w.Write( flag, 1 );
					if ( flag != 0 )
					{
						high = input.Read( 5 );
						w.Write( high, 5 );
					}

					cascade[j] = (int)(high * 8 + low);
				}

				for ( var j = 0; j < classifications; j++ )
				for ( var k = 0; k < 8; k++ )
				{
					if ( (cascade[j] & (1 << k)) == 0 ) continue;

					var book = input.Read( 8 );
					w.Write( book, 8 );
					if ( book >= codebookCount )
						throw new InvalidDataException( "Invalid residue book" );
				}
			}

			// Mappings: always type 0.
			var mappingCountLess1 = input.Read( 6 );
			var mappingCount = (int)mappingCountLess1 + 1;
			w.Write( mappingCountLess1, 6 );

			for ( var i = 0; i < mappingCount; i++ )
			{
				w.Write( 0, 16 );

				var submapsFlag = input.Read( 1 );
				w.Write( submapsFlag, 1 );

				var submaps = 1;
				if ( submapsFlag != 0 )
				{
					var submapsLess1 = input.Read( 4 );
					submaps = (int)submapsLess1 + 1;
					w.Write( submapsLess1, 4 );
				}

				var squarePolar = input.Read( 1 );
				w.Write( squarePolar, 1 );

				if ( squarePolar != 0 )
				{
					var couplingLess1 = input.Read( 8 );
					var couplingSteps = (int)couplingLess1 + 1;
					w.Write( couplingLess1, 8 );

					var bits = CodebookLibrary.ILog( (uint)(channels - 1) );
					for ( var j = 0; j < couplingSteps; j++ )
					{
						var magnitude = input.Read( bits );
						var angle = input.Read( bits );
						w.Write( magnitude, bits );
						w.Write( angle, bits );

						if ( angle == magnitude || magnitude >= channels || angle >= channels )
							throw new InvalidDataException( "Invalid coupling" );
					}
				}

				// A rare reserved field that Wwise leaves in.
				var reserved = input.Read( 2 );
				w.Write( reserved, 2 );
				if ( reserved != 0 )
					throw new InvalidDataException( "Mapping reserved field is nonzero" );

				if ( submaps > 1 )
				{
					for ( var j = 0; j < channels; j++ )
					{
						var mux = input.Read( 4 );
						w.Write( mux, 4 );
						if ( mux >= submaps )
							throw new InvalidDataException( "Mapping mux >= submaps" );
					}
				}

				for ( var j = 0; j < submaps; j++ )
				{
					w.Write( input.Read( 8 ), 8 ); // unused time domain configuration

					var floorNumber = input.Read( 8 );
					w.Write( floorNumber, 8 );
					if ( floorNumber >= floorCount )
						throw new InvalidDataException( "Invalid floor mapping" );

					var residueNumber = input.Read( 8 );
					w.Write( residueNumber, 8 );
					if ( residueNumber >= residueCount )
						throw new InvalidDataException( "Invalid residue mapping" );
				}
			}

			// Modes
			var modeCountLess1 = input.Read( 6 );
			var modeCount = (int)modeCountLess1 + 1;
			w.Write( modeCountLess1, 6 );

			modeBlockflag = new bool[modeCount];
			modeBits = CodebookLibrary.ILog( (uint)(modeCount - 1) );

			for ( var i = 0; i < modeCount; i++ )
			{
				var blockFlag = input.Read( 1 );
				w.Write( blockFlag, 1 );
				modeBlockflag[i] = blockFlag != 0;

				w.Write( 0, 16 ); // window type
				w.Write( 0, 16 ); // transform type

				var mapping = input.Read( 8 );
				w.Write( mapping, 8 );
				if ( mapping >= mappingCount )
					throw new InvalidDataException( "Invalid mode mapping" );
			}

			w.Write( 1, 1 ); // framing

			if ( (input.TotalBitsRead + 7) / 8 != setup.Size )
				throw new InvalidDataException( "Didn't read exactly the setup packet" );
			if ( setup.NextOffset != dataOffset + firstAudioPacketOffset )
				throw new InvalidDataException( "First audio packet doesn't follow the setup packet" );

			ogg.WritePacket( w.ToArray(), 0, first: false, last: false );
		}

		// ---- audio packets ----
		var blocksize0 = 1 << blocksize0Pow;
		var blocksize1 = 1 << blocksize1Pow;
		var modeMask = (1 << modeBits) - 1;
		var dataEnd = dataOffset + dataSize;
		var at2 = dataOffset + firstAudioPacketOffset;

		// Wwise packet -> mode number of its first byte.
		int ModeOf( Packet p ) => modPackets ? wem[p.PayloadOffset] & modeMask : (wem[p.PayloadOffset] >> 1) & modeMask;

		var granule = 0L;
		var previousBlock = 0;
		var packetIndex = 0;
		var prevBlockflag = false;
		byte[]? pending = null;
		long pendingGranule = 0;

		while ( at2 < dataEnd )
		{
			var packet = ReadPacket( at2 );
			at2 = packet.NextOffset;

			if ( packet.Size == 0 )
				continue;
			if ( packet.NextOffset > dataEnd )
				throw new InvalidDataException( "Audio packet runs past the data chunk" );

			var mode = ModeOf( packet );
			if ( mode >= modeBlockflag.Length )
				throw new InvalidDataException( $"Mode {mode} out of range" );

			var block = modeBlockflag[mode] ? blocksize1 : blocksize0;
			if ( packetIndex > 0 )
				granule += previousBlock / 4 + block / 4;
			previousBlock = block;
			packetIndex++;

			byte[] data;
			if ( modPackets )
			{
				// Rebuild the packet type bit and, for long blocks, the previous/next window shape bits.
				var w = new BitWriter();
				w.Write( 0, 1 ); // audio packet

				var first = wem[packet.PayloadOffset];
				w.Write( (uint)(first & modeMask), modeBits );

				if ( modeBlockflag[mode] )
				{
					var nextLong = false;
					if ( packet.NextOffset + headerSize <= dataEnd )
					{
						var next = ReadPacket( packet.NextOffset );
						if ( next.Size > 0 && next.NextOffset <= dataEnd )
						{
							var nextMode = ModeOf( next );
							nextLong = nextMode < modeBlockflag.Length && modeBlockflag[nextMode];
						}
					}

					w.Write( prevBlockflag ? 1u : 0u, 1 );
					w.Write( nextLong ? 1u : 0u, 1 );
				}

				prevBlockflag = modeBlockflag[mode];

				// The rest of the first byte, then the remaining bytes unchanged.
				w.Write( (uint)(first >> modeBits), 8 - modeBits );
				for ( var i = 1; i < packet.Size; i++ )
					w.Write( wem[packet.PayloadOffset + i], 8 );

				data = w.ToArray();
			}
			else
			{
				data = wem.AsSpan( packet.PayloadOffset, packet.Size ).ToArray();
			}

			// Hold each page back one packet so the final page can be flagged as the end of the stream.
			if ( pending is not null )
				ogg.WritePacket( pending, pendingGranule, first: false, last: false );

			pending = data;
			pendingGranule = granule;
		}

		if ( pending is null )
			throw new InvalidDataException( "No audio packets" );

		// The last page's position is the true length (the final block usually overhangs).
		if ( sampleCount > 0 && sampleCount < pendingGranule )
			pendingGranule = sampleCount;

		ogg.WritePacket( pending, pendingGranule, first: false, last: true );
		return ogg.ToArray();
	}

	static void WriteVorbisString( BitWriter w )
	{
		foreach ( var c in "vorbis"u8 )
			w.Write( c, 8 );
	}
}
