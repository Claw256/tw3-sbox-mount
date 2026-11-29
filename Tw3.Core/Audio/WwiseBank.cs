using System.Buffers.Binary;
using Tw3.Archive;

namespace Tw3.Audio;

/// <summary>One audio file embedded in a soundbank. <see cref="Offset"/> is relative to the start of the bank.</summary>
public sealed record BankWem( uint Id, int Offset, int Size );

/// <summary>One RIFF-style chunk inside a Wwise soundbank. <see cref="PayloadOffset"/> is relative to the start of the bank.</summary>
public sealed record BankChunk( string Tag, long PayloadOffset, int Size );

/// <summary>
/// A Wwise soundbank ("BKHD"). All soundbanks in the game start BKHD, optionally followed by DIDX (the embedded audio index:
/// u32 id, u32 offset into DATA, u32 size per file), DATA (the audio itself), HIRC (the event and sound hierarchy),
/// and optional STID/INIT/STMG/ENVS/PLAT chunks.
/// </summary>
public static class WwiseBank
{
	/// <summary>Enumerates all top-level chunks in a soundbank without reading their payloads.</summary>
	public static List<BankChunk> ReadChunks( SoundCache cache, SoundCacheEntry bank )
	{
		var chunks = new List<BankChunk>();
		var at = 0L;

		while ( at + 8 <= bank.Size )
		{
			var hdr = cache.Read( bank, at, 8 );
			var tag = System.Text.Encoding.ASCII.GetString( hdr, 0, 4 );
			var size = BinaryPrimitives.ReadUInt32LittleEndian( hdr.AsSpan( 4 ) );
			var payloadOffset = at + 8;

			if ( payloadOffset + size > bank.Size )
				break;

			chunks.Add( new BankChunk( tag, payloadOffset, (int)size ) );
			at = payloadOffset + size;
		}

		return chunks;
	}

	/// <summary>Lists the audio embedded in a bank, reading only the header chunks.</summary>
	public static List<BankWem> ReadIndex( SoundCache cache, SoundCacheEntry bank )
	{
		var wems = new List<BankWem>();

		// BKHD
		var head = cache.Read( bank, 0, (int)Math.Min( bank.Size, 8 ) );
		if ( !head.AsSpan( 0, 4 ).SequenceEqual( "BKHD"u8 ) )
			throw new InvalidDataException( $"{bank.Name}: not a soundbank" );

		var at = 8L + BinaryPrimitives.ReadUInt32LittleEndian( head.AsSpan( 4 ) );
		if ( at + 8 > bank.Size )
			return wems;

		// DIDX (absent in banks that only hold events)
		var didx = cache.Read( bank, at, 8 );
		if ( !didx.AsSpan( 0, 4 ).SequenceEqual( "DIDX"u8 ) )
			return wems;

		var didxSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( didx.AsSpan( 4 ) );
		var table = cache.Read( bank, at + 8, didxSize );
		at += 8 + didxSize;

		// DATA: offsets in the index are relative to the start of its payload.
		var data = cache.Read( bank, at, 8 );
		if ( !data.AsSpan( 0, 4 ).SequenceEqual( "DATA"u8 ) )
			return wems;

		var dataStart = at + 8;
		var dataSize = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 4 ) );

		for ( var i = 0; i + 12 <= table.Length; i += 12 )
		{
			var id = BinaryPrimitives.ReadUInt32LittleEndian( table.AsSpan( i ) );
			var offset = BinaryPrimitives.ReadUInt32LittleEndian( table.AsSpan( i + 4 ) );
			var size = BinaryPrimitives.ReadUInt32LittleEndian( table.AsSpan( i + 8 ) );

			if ( (long)offset + size > dataSize )
				throw new InvalidDataException( $"{bank.Name}: embedded file {id} runs past the DATA chunk" );

			wems.Add( new BankWem( id, (int)(dataStart + offset), (int)size ) );
		}

		return wems;
	}
}
