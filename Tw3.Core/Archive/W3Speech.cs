using System.Buffers.Binary;

namespace Tw3.Archive;

/// <summary>One voice-line entry in a <c>.w3speech</c> archive.</summary>
/// <param name="StringId">Decoded real game <c>StringId</c> (<c>StoredId ^ IdKey</c>), matching <c>W3Strings</c> and scene dialogue lines.</param>
/// <param name="StoredId">Obfuscated id as stored in the <c>.w3speech</c> table of contents.</param>
/// <param name="IdHigh">High 32-bit id word stored in the TOC (0 in retail speech archives).</param>
/// <param name="WemOffset">Absolute byte offset of the WEM audio record in the <c>.w3speech</c> file.</param>
/// <param name="WemSize">Byte size of the WEM audio record (4-byte RIFF length prefix + RIFF WEM payload + 8-byte duration/flags trailer).</param>
/// <param name="Cr2wOffset">Absolute byte offset of the paired lipsync CR2W payload.</param>
/// <param name="Cr2wSize">Byte size of the paired lipsync CR2W payload.</param>
public readonly record struct SpeechEntry(
	uint StringId,
	uint StoredId,
	uint IdHigh,
	long WemOffset,
	long WemSize,
	long Cr2wOffset,
	long Cr2wSize );

/// <summary>
/// Reader for The Witcher 3 <c>.w3speech</c> voice-over archives (e.g. <c>content\content0\enpc.w3speech</c>, 4.2 GB).
/// Keeps only the lightweight table of contents in memory and reads individual <c>.wem</c> payloads on demand via
/// <see cref="RandomAccess.Read(Microsoft.Win32.SafeHandles.SafeFileHandle, Span{byte}, long)"/> over a shared read-only <see cref="FileStream"/>.
///
/// Binary layout (all little-endian, verified against <c>content\content0\enpc.w3speech</c>):
/// <code>
/// "CPSW" (4)   u32 version (0xA4)   u16 key1
/// packed int N (VLQ, same encoding as W3Strings)
/// N x 40-byte entries: { u32 storedId, u32 idHigh, u64 wemOffset, u64 wemSize, u64 cr2wOffset, u64 cr2wSize }
/// u16 key2
/// payloads... (each WEM record starts with u32 riffLength, followed by riffLength bytes of "RIFF..." WEM audio, followed by float32 duration + u32 flags)
/// </code>
/// </summary>
public sealed class W3Speech : IDisposable
{
	/// <summary>The "CPSW" magic as a little-endian u32.</summary>
	public const uint Magic = 0x57535043;

	const int EntrySize = 40;

	/// <summary>
	/// Known <c>(key1 &lt;&lt; 16) | key2</c> -&gt; 32-bit <c>IdKey</c> XOR masks, verified against all 18 retail
	/// <c>content0\*.w3strings</c> files and <c>enpc.w3speech</c>.
	/// </summary>
	static readonly Dictionary<uint, uint> KnownIdKeys = new()
	{
		[0x00000000u] = 0x00000000u, // unencrypted (ar, br, cn, esmx, kr, tr, ua)
		[0x43975139u] = 0x79321793u, // en
		[0x24987354u] = 0x21793217u, // cz
		[0x75886138u] = 0x42791159u, // de
		[0x18796651u] = 0x42387566u, // es
		[0x23863176u] = 0x75921975u, // fr
		[0x42378932u] = 0x67823218u, // hu
		[0x45931894u] = 0x12375973u, // it
		[0x54834893u] = 0x59825646u, // jp
		[0x83496237u] = 0x73946816u, // pl
		[0x63481486u] = 0x42386347u, // ru
		[0x18632176u] = 0x16875467u, // zh
	};

	readonly FileStream _stream;
	readonly Dictionary<uint, SpeechEntry> _entries;
	readonly uint _firstStringId;

	/// <summary>Absolute path of the opened <c>.w3speech</c> file.</summary>
	public string Path { get; }

	/// <summary>Header version field (0xA4 in retail files).</summary>
	public uint Version { get; }

	/// <summary>First 16-bit key word from the header (offset 8).</summary>
	public ushort Key1 { get; }

	/// <summary>Second 16-bit key word stored immediately after the TOC.</summary>
	public ushort Key2 { get; }

	/// <summary>32-bit XOR mask applied to stored TOC ids to recover real <c>StringId</c>s.</summary>
	public uint IdKey { get; }

	/// <summary>Table of contents keyed by real game <c>StringId</c>.</summary>
	public IReadOnlyDictionary<uint, SpeechEntry> Entries => _entries;

	/// <summary>Total number of voice lines indexed in the TOC.</summary>
	public int Count => _entries.Count;

	/// <summary>First <c>StringId</c> in TOC order (0 if empty), useful for smoke tests.</summary>
	public uint FirstStringId => _firstStringId;

	W3Speech( string path, FileStream stream, uint version, ushort key1, ushort key2, uint idKey, Dictionary<uint, SpeechEntry> entries, uint firstStringId )
	{
		Path = path;
		_stream = stream;
		Version = version;
		Key1 = key1;
		Key2 = key2;
		IdKey = idKey;
		_entries = entries;
		_firstStringId = firstStringId;
	}

	/// <summary>
	/// Opens a <c>.w3speech</c> archive and parses only its table of contents.
	/// </summary>
	/// <param name="path">Path to the <c>.w3speech</c> file.</param>
	/// <param name="idKeyOverride">Optional explicit XOR key override if a non-standard language key is used.</param>
	public static W3Speech Open( string path, uint? idKeyOverride = null )
	{
		var stream = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.RandomAccess );
		try
		{
			var handle = stream.SafeFileHandle;
			var fileLength = stream.Length;
			if ( fileLength < 16 )
				throw new InvalidDataException( $"{path}: file too small to be a .w3speech archive" );

			Span<byte> header = stackalloc byte[16];
			ReadExact( handle, header, 0, path );

			if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Magic )
				throw new InvalidDataException( $"{path}: not a CPSW .w3speech archive" );

			var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
			var key1 = BinaryPrimitives.ReadUInt16LittleEndian( header[8..] );

			var pos = 10;
			var count = ReadPackedInt( header, ref pos );
			if ( count < 0 )
				throw new InvalidDataException( $"{path}: negative TOC entry count {count}" );

			var tocBytes = (long)count * EntrySize;
			var key2Offset = pos + tocBytes;
			if ( key2Offset + 2 > fileLength )
				throw new InvalidDataException( $"{path}: TOC ({count} entries) runs past end of file" );

			// Read TOC + trailing u16 key2 in one sequential read (~2.6 MB for enpc.w3speech).
			var tocBuffer = new byte[tocBytes + 2];
			ReadExact( handle, tocBuffer, pos, path );

			var key2 = BinaryPrimitives.ReadUInt16LittleEndian( tocBuffer.AsSpan( (int)tocBytes, 2 ) );
			var combinedKey = ( (uint)key1 << 16 ) | key2;

			uint idKey;
			if ( idKeyOverride is uint explicitKey )
			{
				idKey = explicitKey;
			}
			else if ( !KnownIdKeys.TryGetValue( combinedKey, out idKey ) )
			{
				throw new NotSupportedException( $"{path}: unknown .w3speech key pair (key1=0x{key1:X4}, key2=0x{key2:X4}, combined=0x{combinedKey:X8})" );
			}

			var entries = new Dictionary<uint, SpeechEntry>( count );
			uint firstId = 0;

			for ( var i = 0; i < count; i++ )
			{
				var row = tocBuffer.AsSpan( i * EntrySize, EntrySize );
				var storedId = BinaryPrimitives.ReadUInt32LittleEndian( row );
				var idHigh = BinaryPrimitives.ReadUInt32LittleEndian( row[4..] );
				var wemOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( row[8..] );
				var wemSize = (long)BinaryPrimitives.ReadUInt64LittleEndian( row[16..] );
				var cr2wOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian( row[24..] );
				var cr2wSize = (long)BinaryPrimitives.ReadUInt64LittleEndian( row[32..] );

				if ( wemOffset < 0 || wemSize < 0 || wemOffset + wemSize > fileLength )
					throw new InvalidDataException( $"{path}: entry {i} WEM range [{wemOffset}, +{wemSize}] exceeds file length {fileLength}" );

				var stringId = storedId ^ idKey;
				if ( i == 0 )
					firstId = stringId;

				entries[stringId] = new SpeechEntry( stringId, storedId, idHigh, wemOffset, wemSize, cr2wOffset, cr2wSize );
			}

			return new W3Speech( path, stream, version, key1, key2, idKey, entries, firstId );
		}
		catch
		{
			stream.Dispose();
			throw;
		}
	}

	/// <summary>Resolves the 32-bit <c>IdKey</c> XOR mask for a known <c>(key1, key2)</c> pair.</summary>
	public static bool TryGetKnownIdKey( ushort key1, ushort key2, out uint idKey ) =>
		KnownIdKeys.TryGetValue( ( (uint)key1 << 16 ) | key2, out idKey );

	/// <summary>Returns true if the archive contains a voice line for the given real <paramref name="stringId"/>.</summary>
	public bool Contains( uint stringId ) => _entries.ContainsKey( stringId );

	/// <summary>Looks up the TOC entry for a real <paramref name="stringId"/>.</summary>
	public bool TryGetEntry( uint stringId, out SpeechEntry entry ) => _entries.TryGetValue( stringId, out entry );

	/// <summary>Reads and returns the raw <c>"RIFF"</c> <c>.wem</c> audio payload for <paramref name="stringId"/>.</summary>
	public byte[] ReadWem( uint stringId )
	{
		if ( !_entries.TryGetValue( stringId, out var entry ) )
			throw new KeyNotFoundException( $"{Path}: speech entry {stringId} not found" );

		return ReadWem( entry );
	}

	/// <summary>Attempts to read the raw <c>"RIFF"</c> <c>.wem</c> audio payload for <paramref name="stringId"/>.</summary>
	public bool TryReadWem( uint stringId, out byte[] wem )
	{
		if ( !_entries.TryGetValue( stringId, out var entry ) )
		{
			wem = Array.Empty<byte>();
			return false;
		}

		wem = ReadWem( entry );
		return true;
	}

	/// <summary>Reads and returns the raw <c>"RIFF"</c> <c>.wem</c> audio payload for <paramref name="entry"/>.</summary>
	public byte[] ReadWem( SpeechEntry entry )
	{
		if ( entry.WemSize < 12 )
			throw new InvalidDataException( $"{Path}: speech entry {entry.StringId} WEM record too small ({entry.WemSize} bytes)" );

		var handle = _stream.SafeFileHandle;
		Span<byte> prefix = stackalloc byte[8];
		ReadExact( handle, prefix, entry.WemOffset, Path );

		long payloadOffset;
		int payloadLength;

		// Standard CPSW WEM record: u32 riffLength followed by "RIFF..." payload (and trailing float32 duration + u32 flags).
		var prefixedLength = BinaryPrimitives.ReadUInt32LittleEndian( prefix );
		if ( prefix[4..8].SequenceEqual( "RIFF"u8 ) && prefixedLength >= 12 && 4L + prefixedLength <= entry.WemSize )
		{
			payloadOffset = entry.WemOffset + 4;
			payloadLength = (int)prefixedLength;
		}
		else if ( prefix[..4].SequenceEqual( "RIFF"u8 ) )
		{
			payloadOffset = entry.WemOffset;
			payloadLength = checked((int)entry.WemSize);
		}
		else
		{
			throw new InvalidDataException( $"{Path}: speech entry {entry.StringId} does not contain a RIFF WEM payload" );
		}

		var wem = new byte[payloadLength];
		ReadExact( handle, wem, payloadOffset, Path );
		return wem;
	}

	static void ReadExact( Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> destination, long offset, string path )
	{
		var total = 0;
		while ( total < destination.Length )
		{
			var n = RandomAccess.Read( handle, destination[total..], offset + total );
			if ( n == 0 )
				throw new EndOfStreamException( $"{path}: unexpected EOF at offset {offset + total}" );
			total += n;
		}
	}

	static int ReadPackedInt( ReadOnlySpan<byte> data, ref int pos )
	{
		if ( pos >= data.Length )
			throw new InvalidDataException( "truncated packed int" );

		var b = data[pos++];
		var neg = ( b & 0x80 ) != 0;
		var value = b & 0x3F;
		var more = ( b & 0x40 ) != 0;
		var shift = 6;

		while ( more )
		{
			if ( pos >= data.Length || shift > 27 )
				throw new InvalidDataException( "bad packed int" );

			b = data[pos++];
			value |= ( b & 0x7F ) << shift;
			more = ( b & 0x80 ) != 0;
			shift += 7;
		}

		return neg ? -value : value;
	}

	public void Dispose() => _stream.Dispose();
}
