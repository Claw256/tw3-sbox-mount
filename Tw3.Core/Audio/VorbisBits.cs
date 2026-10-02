namespace Tw3.Audio;

/// <summary>Reads bits least-significant-bit first, the order Vorbis (and Wwise's repacking of it) uses.</summary>
public sealed class BitReader
{
	readonly byte[] _data;
	readonly int _start;
	readonly int _length;
	long _bit;

	public BitReader( byte[] data, int start, int length )
	{
		if ( start < 0 || length < 0 || start + length > data.Length )
			throw new ArgumentOutOfRangeException( nameof( length ) );

		_data = data;
		_start = start;
		_length = length;
	}

	public long TotalBitsRead => _bit;

	public uint Read( int bits )
	{
		uint value = 0;
		for ( var i = 0; i < bits; i++ )
		{
			var byteIndex = (int)(_bit >> 3);
			if ( byteIndex >= _length )
				throw new InvalidDataException( "Vorbis setup data ended early" );

			var bit = (uint)((_data[_start + byteIndex] >> (int)(_bit & 7)) & 1);
			value |= bit << i;
			_bit++;
		}
		return value;
	}
}

/// <summary>Writes bits least-significant-bit first.</summary>
public sealed class BitWriter
{
	readonly List<byte> _bytes = [];
	int _current;
	int _count;

	public void Write( uint value, int bits )
	{
		for ( var i = 0; i < bits; i++ )
		{
			_current |= (int)((value >> i) & 1) << _count;
			if ( ++_count == 8 )
			{
				_bytes.Add( (byte)_current );
				_current = 0;
				_count = 0;
			}
		}
	}

	/// <summary>Pads the last byte with zero bits.</summary>
	public void FlushToByte()
	{
		if ( _count > 0 )
		{
			_bytes.Add( (byte)_current );
			_current = 0;
			_count = 0;
		}
	}

	public byte[] ToArray()
	{
		FlushToByte();
		return [.. _bytes];
	}
}

/// <summary>Writes an Ogg bitstream, one packet per page.</summary>
public sealed class OggWriter
{
	const uint Poly = 0x04C11DB7;
	static readonly uint[] CrcTable = BuildCrcTable();

	readonly MemoryStream _out = new();
	readonly uint _serial;
	uint _sequence;

	public OggWriter( uint serial = 0x57335747 ) => _serial = serial;

	static uint[] BuildCrcTable()
	{
		var table = new uint[256];
		for ( uint i = 0; i < 256; i++ )
		{
			var r = i << 24;
			for ( var k = 0; k < 8; k++ )
				r = (r & 0x80000000) != 0 ? (r << 1) ^ Poly : r << 1;
			table[i] = r;
		}
		return table;
	}

	/// <summary>Writes one complete packet as its own page.</summary>
	public void WritePacket( byte[] packet, long granule, bool first, bool last )
	{
		// Lacing: 255-byte segments, then a final shorter one (a zero length when the size is a multiple of 255).
		var segments = packet.Length / 255 + 1;
		if ( segments > 255 )
			throw new NotSupportedException( $"Packet of {packet.Length} bytes needs a continued page" );

		var page = new byte[27 + segments + packet.Length];
		"OggS"u8.CopyTo( page );
		page[4] = 0; // stream structure version
		page[5] = (byte)((first ? 0x02 : 0) | (last ? 0x04 : 0));
		BitConverter.TryWriteBytes( page.AsSpan( 6 ), granule );
		BitConverter.TryWriteBytes( page.AsSpan( 14 ), _serial );
		BitConverter.TryWriteBytes( page.AsSpan( 18 ), _sequence++ );
		page[26] = (byte)segments;

		for ( var i = 0; i < segments - 1; i++ ) page[27 + i] = 255;
		page[27 + segments - 1] = (byte)(packet.Length % 255);

		packet.CopyTo( page, 27 + segments );

		var crc = 0u;
		foreach ( var b in page )
			crc = (crc << 8) ^ CrcTable[(byte)(crc >> 24) ^ b];
		BitConverter.TryWriteBytes( page.AsSpan( 22 ), crc );

		_out.Write( page );
	}

	public byte[] ToArray() => _out.ToArray();
}
