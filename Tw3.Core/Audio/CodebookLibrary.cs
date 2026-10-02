using System.Buffers.Binary;

namespace Tw3.Audio;

/// <summary>
/// Wwise strips Vorbis codebooks out of its files and refers to them by id in a shared library
/// (the "packed codebooks" file, from the ww2ogg project, BSD-3-Clause: Copyright (c) 2002 Xiph.org Foundation,
/// 2009-2016 Adam Gashlin). The file is the codebook data followed by an offset table, with the table's start in the last u32.
/// Each packed codebook is rebuilt here into the standard Vorbis codebook layout.
/// </summary>
public sealed class CodebookLibrary
{
	readonly byte[] _data;
	readonly int[] _offsets;

	CodebookLibrary( byte[] data, int[] offsets )
	{
		_data = data;
		_offsets = offsets;
	}

	public int Count => _offsets.Length - 1;

	public static CodebookLibrary Load( byte[] file )
	{
		var tableStart = (int)BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( file.Length - 4 ) );
		var count = (file.Length - tableStart) / 4;
		var offsets = new int[count];
		for ( var i = 0; i < count; i++ )
			offsets[i] = (int)BinaryPrimitives.ReadUInt32LittleEndian( file.AsSpan( tableStart + i * 4 ) );

		return new CodebookLibrary( file, offsets );
	}

	/// <summary>Rebuilds library codebook <paramref name="id"/> into <paramref name="output"/>.</summary>
	public void Rebuild( int id, BitWriter output )
	{
		if ( id < 0 || id >= Count )
			throw new InvalidDataException( $"Invalid codebook id {id}" );

		var start = _offsets[id];
		var size = _offsets[id + 1] - start;
		var reader = new BitReader( _data, start, size );

		Rebuild( reader, size, output );
	}

	/// <summary>
	/// Packed codebook to standard codebook. <paramref name="size"/> is the packed byte size to check against (0 skips the check).
	/// </summary>
	public static void Rebuild( BitReader input, int size, BitWriter output )
	{
		// IN: 4 bit dimensions, 14 bit entry count. OUT: 24 bit "BCV" id, 16 bit dimensions, 24 bit entry count.
		var dimensions = input.Read( 4 );
		var entries = input.Read( 14 );

		output.Write( 0x564342, 24 );
		output.Write( dimensions, 16 );
		output.Write( entries, 24 );

		var ordered = input.Read( 1 );
		output.Write( ordered, 1 );

		if ( ordered != 0 )
		{
			var initialLength = input.Read( 5 );
			output.Write( initialLength, 5 );

			uint current = 0;
			while ( current < entries )
			{
				var bits = ILog( entries - current );
				var number = input.Read( bits );
				output.Write( number, bits );
				current += number;
			}

			if ( current > entries )
				throw new InvalidDataException( "Codebook entry count out of range" );
		}
		else
		{
			// IN: 3 bit codeword length length, 1 bit sparse flag
			var lengthBits = (int)input.Read( 3 );
			var sparse = input.Read( 1 );

			if ( lengthBits == 0 || lengthBits > 5 )
				throw new InvalidDataException( "Nonsense codeword length" );

			output.Write( sparse, 1 );

			for ( var i = 0; i < entries; i++ )
			{
				var present = true;
				if ( sparse != 0 )
				{
					var flag = input.Read( 1 );
					output.Write( flag, 1 );
					present = flag != 0;
				}

				if ( present )
					output.Write( input.Read( lengthBits ), 5 ); // OUT: 5 bit codeword length - 1
			}
		}

		// IN: 1 bit lookup type. OUT: 4 bit lookup type.
		var lookupType = input.Read( 1 );
		output.Write( lookupType, 4 );

		if ( lookupType == 1 )
		{
			var min = input.Read( 32 );
			var max = input.Read( 32 );
			var valueLength = input.Read( 4 );
			var sequence = input.Read( 1 );
			output.Write( min, 32 );
			output.Write( max, 32 );
			output.Write( valueLength, 4 );
			output.Write( sequence, 1 );

			var quantValues = QuantValues( entries, dimensions );
			for ( var i = 0; i < quantValues; i++ )
			{
				var value = input.Read( (int)valueLength + 1 );
				output.Write( value, (int)valueLength + 1 );
			}
		}
		else if ( lookupType != 0 )
		{
			throw new InvalidDataException( "Invalid codebook lookup type" );
		}

		// All bytes must be used. If every bit of the last byte is used there is one extra zero byte.
		if ( size != 0 && input.TotalBitsRead / 8 + 1 != size )
			throw new InvalidDataException( $"Codebook size mismatch: expected {size}, used {input.TotalBitsRead / 8 + 1}" );
	}

	public static int ILog( uint v )
	{
		var r = 0;
		while ( v != 0 )
		{
			r++;
			v >>= 1;
		}
		return r;
	}

	/// <summary>How many lookup values a type-1 codebook stores (the libvorbis definition).</summary>
	static int QuantValues( uint entries, uint dimensions )
	{
		var bits = ILog( entries );
		var vals = (int)(entries >> (int)((bits - 1) * (dimensions - 1) / dimensions));

		while ( true )
		{
			long acc = 1, acc1 = 1;
			for ( var i = 0; i < dimensions; i++ )
			{
				acc *= vals;
				acc1 *= vals + 1;
			}

			if ( acc <= entries && acc1 > entries ) return vals;
			if ( acc > entries ) vals--;
			else vals++;
		}
	}
}
