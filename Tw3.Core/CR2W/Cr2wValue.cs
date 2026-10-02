using System.Buffers.Binary;

namespace Tw3.CR2W;

/// <summary>A decoded CR2W property value.</summary>
public abstract record Cr2wValue;

/// <summary>A property list (a chunk body or an embedded struct). Entries keep file order.</summary>
public sealed record Cr2wStruct( List<Cr2wField> Fields ) : Cr2wValue
{
	public Cr2wValue? Get( string name ) => Fields.FirstOrDefault( f => f.Name == name )?.Value;
	public T? Get<T>( string name ) where T : Cr2wValue => Get( name ) as T;
}

public sealed record Cr2wField( string Name, string TypeName, Cr2wValue Value );

/// <summary>An array; <see cref="ElementType"/> is the type text after "array:N,M,".</summary>
public sealed record Cr2wArray( string ElementType, List<Cr2wValue> Items ) : Cr2wValue;

/// <summary>An integer, float, bool, handle or name. Integers are widened to long; bool is 0/1; CName and enum values hold the resolved text.</summary>
public sealed record Cr2wScalar( long Integer, double Real, string? Text ) : Cr2wValue;

/// <summary>A value this reader could not decode: the type name and the raw bytes (kept for the sweep tally).</summary>
public sealed record Cr2wRaw( string TypeName, byte[] Bytes ) : Cr2wValue;

/// <summary>A length-prefixed byte blob (SharedDataBuffer); often an embedded CR2W file, which <see cref="Cr2wFile.Parse"/> reads.</summary>
public sealed record Cr2wBlob( string TypeName, byte[] Bytes ) : Cr2wValue;

/// <summary>
/// Typed property reader on top of <see cref="Cr2wFile"/>. Verified layout: a property is nameIdx u16, typeIdx u16, size u32 (counts itself), value.
/// A struct (and a chunk body) is one leading byte, a property list and a u16 0 terminator. An array is a u32 count and then the elements
/// (struct elements again carry the leading byte). Types not in the primitive table are tried as structs, and kept as <see cref="Cr2wRaw"/> if that does not fit.
/// </summary>
public static class Cr2wReader
{
	static readonly Dictionary<string, int> PrimitiveSizes = new()
	{
		["Bool"] = 1, ["Int8"] = 1, ["Uint8"] = 1, ["Int16"] = 2, ["Uint16"] = 2, ["Int32"] = 4, ["Uint32"] = 4,
		["Int64"] = 8, ["Uint64"] = 8, ["Float"] = 4, ["Double"] = 8, ["CName"] = 2,
	};

	/// <summary>Reads a chunk as a struct. <paramref name="end"/> is the file offset after the terminator.</summary>
	public static Cr2wStruct ReadChunk( Cr2wFile file, Cr2wChunk chunk, out int end )
	{
		var limit = chunk.DataOffset + chunk.DataSize;
		return ReadStruct( file, chunk.DataOffset, limit, out end );
	}

	static Cr2wStruct ReadStruct( Cr2wFile file, int at, int limit, out int end )
	{
		var data = file.Data;
		var fields = new List<Cr2wField>();
		at++; // leading byte

		while ( true )
		{
			if ( at + 2 > limit )
				throw new InvalidDataException( "struct runs past its bounds" );

			var nameId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at ) );
			if ( nameId == 0 )
			{
				end = at + 2;
				return new Cr2wStruct( fields );
			}

			if ( at + 8 > limit )
				throw new InvalidDataException( "property header runs past its bounds" );

			var typeId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at + 2 ) );
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at + 4 ) );
			if ( size < 4 || at + 4 + size > limit )
				throw new InvalidDataException( $"bad property size {size}" );

			var typeName = file.Names[typeId];
			var valueStart = at + 8;
			var valueEnd = at + 4 + size;
			fields.Add( new Cr2wField( file.Names[nameId], typeName, ReadValue( file, typeName, valueStart, valueEnd ) ) );
			at = valueEnd;
		}
	}

	/// <summary>Decodes a property value occupying exactly [start, end). Never throws; undecodable values become <see cref="Cr2wRaw"/>.</summary>
	public static Cr2wValue ReadValueAt( Cr2wFile file, string type, int start, int end ) => ReadValue( file, type, start, end );

	static Cr2wValue ReadValue( Cr2wFile file, string type, int start, int end )
	{
		try
		{
			var v = TryReadValue( file, type, start, end, out var used );
			if ( v is not null && used == end )
				return v;
		}
		catch ( Exception ex ) when ( ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException )
		{
		}

		return new Cr2wRaw( type, file.Data.AsSpan( start, end - start ).ToArray() );
	}

	static Cr2wValue? TryReadValue( Cr2wFile file, string type, int start, int limit, out int used )
	{
		var data = file.Data;
		used = start;

		if ( type.StartsWith( "array:", StringComparison.Ordinal ) )
		{
			var elementType = ArrayElementType( type );
			var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( start ) );
			if ( count < 0 || count > limit - start )
				return null;

			var at = start + 4;
			var items = new List<Cr2wValue>( count );
			for ( var i = 0; i < count; i++ )
			{
				// Enum elements are single name indices (the whole-property enum rule would otherwise read the array tail as a flag list).
				var isEnum = elementType.Length > 2 && elementType[0] == 'E' && char.IsUpper( elementType[1] );
				int next;
				Cr2wValue? item;
				if ( isEnum )
				{
					if ( at + 2 > limit )
						return null;

					item = NameScalar( file, BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at ) ) );
					next = at + 2;
				}
				else
					item = TryReadValue( file, elementType, at, limit, out next );

				if ( item is null )
					return null;
				items.Add( item );
				at = next;
			}

			used = at;
			return new Cr2wArray( elementType, items );
		}

		if ( PrimitiveSizes.TryGetValue( type, out var width ) )
		{
			if ( start + width > limit )
				return null;

			used = start + width;
			var span = data.AsSpan( start, width );
			return type switch
			{
				"Bool" or "Uint8" => new Cr2wScalar( span[0], span[0], null ),
				"Int8" => new Cr2wScalar( (sbyte)span[0], (sbyte)span[0], null ),
				"Int16" => new Cr2wScalar( BinaryPrimitives.ReadInt16LittleEndian( span ), BinaryPrimitives.ReadInt16LittleEndian( span ), null ),
				"Uint16" => new Cr2wScalar( BinaryPrimitives.ReadUInt16LittleEndian( span ), BinaryPrimitives.ReadUInt16LittleEndian( span ), null ),
				"Int32" => new Cr2wScalar( BinaryPrimitives.ReadInt32LittleEndian( span ), BinaryPrimitives.ReadInt32LittleEndian( span ), null ),
				"Uint32" => new Cr2wScalar( BinaryPrimitives.ReadUInt32LittleEndian( span ), BinaryPrimitives.ReadUInt32LittleEndian( span ), null ),
				"Int64" => new Cr2wScalar( BinaryPrimitives.ReadInt64LittleEndian( span ), BinaryPrimitives.ReadInt64LittleEndian( span ), null ),
				"Uint64" => new Cr2wScalar( (long)BinaryPrimitives.ReadUInt64LittleEndian( span ), BinaryPrimitives.ReadUInt64LittleEndian( span ), null ),
				"Float" => new Cr2wScalar( 0, BinaryPrimitives.ReadSingleLittleEndian( span ), null ),
				"Double" => new Cr2wScalar( 0, BinaryPrimitives.ReadDoubleLittleEndian( span ), null ),
				_ => NameScalar( file, BinaryPrimitives.ReadUInt16LittleEndian( span ) ),
			};
		}

		if ( type == "DeferredDataBuffer" )
		{
			if ( start + 2 > limit )
				return null;

			used = start + 2;
			var idx = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start ) );
			return new Cr2wScalar( idx, idx, null );
		}

		// Enums: one name index (u16) for a plain enum, a list of name indices ended by a u16 0 for a flag set (EDrawableFlags and similar).
		if ( type.Length > 2 && type[0] == 'E' && char.IsUpper( type[1] ) )
		{
			if ( limit - start == 2 )
			{
				used = start + 2;
				return NameScalar( file, BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start ) ) );
			}

			return ReadNameList( file, start, limit, out used );
		}

		if ( type == "String" )
			return ReadString( file, start, limit, out used );

		if ( type == "CGUID" )
		{
			if ( start + 16 > limit )
				return null;

			used = start + 16;
			return new Cr2wScalar( 0, 0, new Guid( data.AsSpan( start, 16 ) ).ToString() );
		}

		// IdTag: one flag byte, then a GUID.
		if ( type == "IdTag" )
		{
			if ( start + 17 > limit )
				return null;

			used = start + 17;
			return new Cr2wScalar( data[start], 0, new Guid( data.AsSpan( start + 1, 16 ) ).ToString() );
		}

		// EntityHandle: a kind byte, a flag byte, then a GUID (the meaning of the two bytes is not established).
		if ( type == "EntityHandle" )
		{
			if ( start + 18 > limit )
				return null;

			used = start + 18;
			return new Cr2wScalar( data[start], data[start + 1], new Guid( data.AsSpan( start + 2, 16 ) ).ToString() );
		}

		// CPhysicalCollision: u32 (always 2 so far), u8 count, that many collision-type names (u16), then two u64 masks. Layout fits all 360 occurrences;
		// the meaning of the u32 and of the masks is not established.
		if ( type == "CPhysicalCollision" )
		{
			if ( start + 5 > limit )
				return null;

			var typeCount = data[start + 4];
			var end = start + 5 + typeCount * 2 + 16;
			if ( end > limit )
				return null;

			var types = new List<Cr2wValue>( typeCount );
			for ( var i = 0; i < typeCount; i++ )
				types.Add( NameScalar( file, BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start + 5 + i * 2 ) ) ) );

			var masks = start + 5 + typeCount * 2;
			var u64a = BinaryPrimitives.ReadUInt64LittleEndian( data.AsSpan( masks ) );
			var u64b = BinaryPrimitives.ReadUInt64LittleEndian( data.AsSpan( masks + 8 ) );
			used = end;
			return new Cr2wStruct( [
				new Cr2wField( "unknown", "Uint32", new Cr2wScalar( BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( start ) ), 0, null ) ),
				new Cr2wField( "types", "array:CName", new Cr2wArray( "CName", types ) ),
				new Cr2wField( "maskA", "Uint64", new Cr2wScalar( (long)u64a, u64a, null ) ),
				new Cr2wField( "maskB", "Uint64", new Cr2wScalar( (long)u64b, u64b, null ) ),
			] );
		}

		if ( type == "LocalizedString" )
		{
			if ( start + 4 > limit )
				return null;

			used = start + 4;
			var id = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( start ) );
			return new Cr2wScalar( id, id, null );
		}

		// TagList: u8 count, then that many name indices.
		if ( type == "TagList" )
		{
			var tagCount = data[start];
			if ( start + 1 + tagCount * 2 > limit )
				return null;

			var tags = new List<Cr2wValue>( tagCount );
			for ( var i = 0; i < tagCount; i++ )
				tags.Add( NameScalar( file, BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start + 1 + i * 2 ) ) ) );

			used = start + 1 + tagCount * 2;
			return new Cr2wArray( "CName", tags );
		}

		// EngineTransform: a flag byte (1 translation, 2 rotation, 4 scale), then three floats for each part present.
		if ( type == "EngineTransform" )
		{
			var flags = data[start];
			var at = start + 1;
			var fields = new List<Cr2wField>();
			foreach ( var (bit, name) in new[] { (1, "translation"), (2, "rotation"), (4, "scale") } )
			{
				if ( (flags & bit) == 0 )
					continue;
				if ( at + 12 > limit )
					return null;

				var parts = new List<Cr2wValue>( 3 );
				for ( var i = 0; i < 3; i++ )
					parts.Add( new Cr2wScalar( 0, BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( at + i * 4 ) ), null ) );
				fields.Add( new Cr2wField( name, "array:Float", new Cr2wArray( "Float", parts ) ) );
				at += 12;
			}

			if ( (flags & ~7) != 0 )
				return null;

			used = at;
			return new Cr2wStruct( fields );
		}

		// SharedDataBuffer: u32 byte count, then the bytes (often an embedded CR2W).
		if ( type == "SharedDataBuffer" )
		{
			var length = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( start ) );
			if ( length < 0 || start + 4 + length > limit )
				return null;

			used = start + 4 + length;
			return new Cr2wBlob( type, data.AsSpan( start + 4, length ).ToArray() );
		}

		// A soft handle is a u16 index (1-based) into the imports table; 0 means none.
		if ( type.StartsWith( "soft:", StringComparison.Ordinal ) )
		{
			if ( start + 2 > limit )
				return null;

			used = start + 2;
			var soft = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start ) );
			if ( soft > file.Imports.Count )
				return null;
			return new Cr2wScalar( soft, soft, soft == 0 ? null : file.Imports[soft - 1].Path );
		}

		if ( type.StartsWith( "handle:", StringComparison.Ordinal ) || type.StartsWith( "ptr:", StringComparison.Ordinal ) )
		{
			if ( start + 4 > limit )
				return null;

			used = start + 4;
			var h = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( start ) );
			return new Cr2wScalar( h, h, null );
		}

		// Anything else: a struct (also covers Vector, Box, Matrix and similar, which are stored as property lists).
		try
		{
			var s = ReadStruct( file, start, limit, out var structEnd );
			used = structEnd;
			return s;
		}
		catch ( InvalidDataException ) when ( limit - start == 2 )
		{
			// A custom enum (no "E" prefix) is one name index.
			var idx = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( start ) );
			if ( idx >= file.Names.Count )
				return null;

			used = start + 2;
			return NameScalar( file, idx );
		}
	}

	static Cr2wArray? ReadNameList( Cr2wFile file, int start, int limit, out int used )
	{
		var names = new List<Cr2wValue>();
		var at = start;
		used = start;
		while ( true )
		{
			if ( at + 2 > limit )
				return null;

			var idx = BinaryPrimitives.ReadUInt16LittleEndian( file.Data.AsSpan( at ) );
			at += 2;
			if ( idx == 0 )
				break;

			names.Add( NameScalar( file, idx ) );
		}

		used = at;
		return new Cr2wArray( "CName", names );
	}

	/// <summary>
	/// A string: a length prefix, then the characters. First byte: bit 7 set = 8-bit characters (otherwise UTF-16), bit 6 = more length follows
	/// (7 more bits in the next byte), low 6 bits = length (low part). Verified against every String property in the .w2ent sweep.
	/// </summary>
	static Cr2wScalar? ReadString( Cr2wFile file, int start, int limit, out int used )
	{
		var data = file.Data;
		used = start;
		if ( start >= limit )
			return null;

		var b = data[start];
		var at = start + 1;
		var wide = (b & 0x80) == 0;
		var length = b & 0x3F;
		if ( (b & 0x40) != 0 )
		{
			if ( at >= limit )
				return null;
			length |= (data[at++] & 0x7F) << 6;
		}

		var bytes = wide ? length * 2 : length;
		if ( at + bytes > limit )
			return null;

		used = at + bytes;
		var text = wide ? System.Text.Encoding.Unicode.GetString( data, at, bytes ) : System.Text.Encoding.Latin1.GetString( data, at, bytes );
		return new Cr2wScalar( 0, 0, text );
	}

	static Cr2wScalar NameScalar( Cr2wFile file, ushort index ) =>
		new( index, index, index < file.Names.Count ? file.Names[index] : null );

	/// <summary>"array:2,0,Float" gives "Float"; "array:2,0,handle:IMaterial" gives "handle:IMaterial".</summary>
	public static string ArrayElementType( string arrayType )
	{
		var parts = arrayType.Split( ',', 3 );
		return parts.Length == 3 ? parts[2] : arrayType;
	}
}

public static partial class Cr2wReaderExtensions
{
	/// <summary>
	/// Reads the parameter list that follows a CMaterialInstance's property list: a u32 count, then entries of u32 size (counting itself), u16 name, u16 type, value.
	/// </summary>
	public static List<Cr2wField> ReadParameters( this Cr2wFile file, Cr2wChunk chunk, int afterProperties )
	{
		var data = file.Data;
		var limit = chunk.DataOffset + chunk.DataSize;
		var at = afterProperties;
		var count = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) );
		at += 4;

		var list = new List<Cr2wField>( count );
		for ( var i = 0; i < count; i++ )
		{
			var size = (int)BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( at ) );
			if ( size < 8 || at + size > limit )
				throw new InvalidDataException( $"bad material parameter size {size}" );

			var name = file.Names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at + 4 ) )];
			var type = file.Names[BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( at + 6 ) )];
			list.Add( new Cr2wField( name, type, Cr2wReader.ReadValueAt( file, type, at + 8, at + size ) ) );
			at += size;
		}

		if ( at != limit )
			throw new InvalidDataException( $"material parameters end {limit - at} bytes short of the chunk" );

		return list;
	}
}
