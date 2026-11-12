using System.Buffers.Binary;
using System.Text;

namespace Tw3.Formats;

/// <summary>One row of the string table: a (stored) string id and where its bytes are.</summary>
/// <param name="Id">Id as stored in the file. In an encrypted file this is <c>realId ^ IdKey</c> (see <see cref="W3Strings.IdKey"/>).</param>
/// <param name="Offset">Byte offset of the string, relative to <see cref="W3Strings.StringsStart"/>.</param>
/// <param name="Length">Length in bytes of the UTF-8 text, not counting the terminating zero byte.</param>
public readonly record struct W3StringEntry( uint Id, uint Offset, uint Length );

/// <summary>One row of the key table: a hash of the string's script key name and the (stored) id it names.</summary>
public readonly record struct W3StringKey( uint Hash, uint Id );

/// <summary>
/// A <c>.w3strings</c> file (localized text, <c>content\content0\&lt;lang&gt;.w3strings</c>), layout verified against the 18 files of the
/// install (see docs/FORMATS.md, "Strings"). Layout, all little-endian:
/// <code>
/// "RTSW" (4)   u32 version (0xA4 in all files)   u16 key (0 = text stored in the clear)
/// packed int N, then N x { u32 id, u32 offset, u32 length }                   (string table, sorted by id)
/// packed int M, then M x { u32 keyHash, u32 id }                              (key table, sorted by hash)
/// u32 (unknown, 4 bytes)   string bytes   2 trailing bytes (unknown)
/// </code>
/// A packed int is 1-5 bytes: first byte bit 7 = sign, bit 6 = more, low 6 bits; later bytes bit 7 = more, low 7 bits.
/// A string lives at <c>StringsStart + offset</c> as <c>length</c> bytes of UTF-8 followed by one zero byte (never encrypted).
/// If the key is not 0 the text bytes are XORed with <c>(byte)( ( length + 1 ) * c[i % 16] )</c> where
/// <c>c[i]</c> is the low byte of the 16-bit word <c>W</c> rotated left by <c>i</c>; <c>W</c> is a per-file constant
/// (bits 8-23 of the id key, found by the decoder from the text itself, see <see cref="CipherWord"/>).
/// </summary>
public sealed class W3Strings
{
	/// <summary>The "RTSW" magic as a little-endian u32.</summary>
	public const uint Magic = 0x57535452;

	readonly byte[] _data;
	readonly Dictionary<uint, int> _byId;
	ushort? _cipherWord;

	/// <summary>Header version field (0xA4 in every retail file).</summary>
	public uint Version { get; }

	/// <summary>Header u16 at offset 8. 0 means the strings are plain text; otherwise they are encrypted.</summary>
	public ushort Key { get; }

	/// <summary>Whether the string bytes are encrypted (<see cref="Key"/> != 0).</summary>
	public bool Encrypted => Key != 0;

	/// <summary>The string table in file order (sorted by stored id).</summary>
	public IReadOnlyList<W3StringEntry> Entries { get; }

	/// <summary>The key table: script key hash to stored id (sorted by hash).</summary>
	public IReadOnlyList<W3StringKey> Keys { get; }

	/// <summary>File offset where the string offsets are anchored (end of the key table plus the 4 unknown bytes).</summary>
	public int StringsStart { get; }

	/// <summary>The 4 unknown bytes in front of the first string.</summary>
	public uint DataHeader { get; }

	/// <summary>
	/// XOR key between real ids and stored ids (<c>stored = real ^ IdKey</c>) when known; 0 for plain files.
	/// For encrypted files it is not in the file and cannot be derived from <see cref="Key"/> (tried), so it is null until
	/// <see cref="InferIdKey"/> sets it from a plain file that shares the key table.
	/// </summary>
	public uint? IdKey { get; private set; }

	W3Strings( byte[] data, uint version, ushort key, W3StringEntry[] entries, W3StringKey[] keys, int stringsStart, uint dataHeader )
	{
		_data = data;
		Version = version;
		Key = key;
		Entries = entries;
		Keys = keys;
		StringsStart = stringsStart;
		DataHeader = dataHeader;
		if ( key == 0 ) IdKey = 0;
		_byId = new Dictionary<uint, int>( entries.Length );
		for ( var i = 0; i < entries.Length; i++ ) _byId.TryAdd( entries[i].Id, i );
	}

	/// <summary>Parses the file's tables. Throws <see cref="InvalidDataException"/> when the layout does not hold. Does not decrypt anything.</summary>
	public static W3Strings Parse( byte[] data )
	{
		if ( data.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian( data ) != Magic ) throw new InvalidDataException( "not a .w3strings file (magic RTSW)" );
		var version = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( 4 ) );
		var key = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 8 ) );
		var pos = 10;

		var n = ReadPackedInt( data, ref pos );
		if ( n < 0 || (long)n * 12 > data.Length - pos ) throw new InvalidDataException( "string table does not fit the file" );
		var entries = new W3StringEntry[n];
		for ( var i = 0; i < n; i++, pos += 12 )
			entries[i] = new W3StringEntry( BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos ) ), BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos + 4 ) ), BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos + 8 ) ) );

		var m = ReadPackedInt( data, ref pos );
		if ( m < 0 || (long)m * 8 > data.Length - pos ) throw new InvalidDataException( "key table does not fit the file" );
		var keys = new W3StringKey[m];
		for ( var i = 0; i < m; i++, pos += 8 )
			keys[i] = new W3StringKey( BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos ) ), BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos + 4 ) ) );

		if ( pos + 4 > data.Length ) throw new InvalidDataException( "no string data" );
		var header = BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( pos ) );
		var start = pos + 4;
		foreach ( var e in entries )
			if ( (long)start + e.Offset + e.Length + 1 > data.Length ) throw new InvalidDataException( $"string {e.Id:X8} runs past the end of the file" );

		return new W3Strings( data, version, key, entries, keys, start, header );
	}

	/// <summary>Reads and parses a file from disk.</summary>
	public static W3Strings Load( string path ) => Parse( File.ReadAllBytes( path ) );

	static int ReadPackedInt( byte[] d, ref int pos )
	{
		if ( pos >= d.Length ) throw new InvalidDataException( "truncated packed int" );
		var b = d[pos++];
		var neg = (b & 0x80) != 0;
		var value = b & 0x3F;
		var more = (b & 0x40) != 0;
		var shift = 6;
		while ( more )
		{
			if ( pos >= d.Length || shift > 27 ) throw new InvalidDataException( "bad packed int" );
			b = d[pos++];
			value |= (b & 0x7F) << shift;
			more = (b & 0x80) != 0;
			shift += 7;
		}
		return neg ? -value : value;
	}

	// ---- decryption ----

	/// <summary>
	/// The 16-bit cipher constant <c>W</c> of an encrypted file (null for plain files). It is not stored in the file, so it is recovered
	/// by trying all 65,536 values on a sample of strings and keeping the one for which every sample decodes to clean UTF-8
	/// (about 90 strings, 40 bytes each; a wrong value never passes). Verified equal to bits 8-23 of the id key for 9 of 11 encrypted files.
	/// </summary>
	public ushort? CipherWord
	{
		get
		{
			if ( !Encrypted ) return null;
			_cipherWord ??= SolveCipherWord();
			return _cipherWord;
		}
	}

	/// <summary>The 16 key bytes <c>c[i]</c> for a cipher word: low byte of <c>W</c> rotated left by i.</summary>
	public static byte[] CipherTable( ushort word )
	{
		var c = new byte[16];
		for ( var i = 0; i < 16; i++ ) c[i] = (byte)( ( word << i ) | ( word >> (16 - i) ) );
		return c;
	}

	ushort SolveCipherWord()
	{
		var sample = new List<W3StringEntry>();
		var long_ = Entries.Where( e => e.Length >= 40 ).ToList();
		if ( long_.Count == 0 ) throw new InvalidDataException( "no string of 40 bytes or more to solve the cipher" );
		var step = Math.Max( 1, long_.Count / 96 );
		for ( var i = 0; i < long_.Count && sample.Count < 96; i += step ) sample.Add( long_[i] );

		const int probe = 40;
		var buf = new byte[probe];
		var bestWord = 0;
		var bestPass = -1;
		var allowedFails = sample.Count / 10;
		for ( var w = 0; w < 65536; w++ )
		{
			var table = CipherTable( (ushort)w );
			var fails = 0;
			var pass = 0;
			foreach ( var e in sample )
			{
				Decode( e, table, buf );
				if ( LooksLikeText( buf, probe ) ) pass++;
				else if ( ++fails > allowedFails ) break;
			}
			if ( fails <= allowedFails && pass > bestPass ) { bestPass = pass; bestWord = w; }
		}
		if ( bestPass < sample.Count - allowedFails ) throw new InvalidDataException( "could not find a cipher word that decodes the sample strings" );
		return (ushort)bestWord;
	}

	/// <summary>XOR-decodes the first <c>dst.Length</c> bytes (or fewer) of an entry into dst.</summary>
	void Decode( W3StringEntry e, byte[] table, Span<byte> dst )
	{
		var n = Math.Min( dst.Length, (int)e.Length );
		var q = (int)( ( e.Length + 1 ) & 0xFF );
		var src = _data.AsSpan( StringsStart + (int)e.Offset, n );
		for ( var i = 0; i < n; i++ ) dst[i] = (byte)( src[i] ^ ( q * table[i & 15] ) );
	}

	/// <summary>True when the bytes are valid UTF-8 without control characters (a possibly cut-off last character is tolerated).</summary>
	static bool LooksLikeText( ReadOnlySpan<byte> b, int count )
	{
		var i = 0;
		while ( i < count )
		{
			int x = b[i];
			if ( x < 0x80 )
			{
				if ( x < 0x20 && x != '\n' && x != '\r' && x != '\t' ) return false;
				if ( x == 0x7F ) return false;
				i++;
				continue;
			}
			var need = x >= 0xF0 && x <= 0xF4 ? 3 : x >= 0xE0 ? 2 : x >= 0xC2 && x < 0xE0 ? 1 : -1;
			if ( need < 0 || x > 0xF4 ) return false;
			if ( i + need >= count ) return true; // cut off by the probe window
			for ( var k = 1; k <= need; k++ ) if ( (b[i + k] & 0xC0) != 0x80 ) return false;
			i += need + 1;
		}
		return true;
	}

	// ---- reading ----

	/// <summary>Whether a stored id exists.</summary>
	public bool Contains( uint storedId ) => _byId.ContainsKey( storedId );

	/// <summary>The entry for a stored id.</summary>
	public bool TryGetEntry( uint storedId, out W3StringEntry entry )
	{
		if ( _byId.TryGetValue( storedId, out var i ) ) { entry = Entries[i]; return true; }
		entry = default;
		return false;
	}

	/// <summary>The decoded UTF-8 bytes of an entry (without the terminating zero).</summary>
	public byte[] GetBytes( W3StringEntry e )
	{
		var result = new byte[e.Length];
		if ( !Encrypted )
		{
			_data.AsSpan( StringsStart + (int)e.Offset, (int)e.Length ).CopyTo( result );
			return result;
		}
		Decode( e, CipherTable( CipherWord!.Value ), result );
		return result;
	}

	/// <summary>The text of a stored id, or null when absent.</summary>
	public string? Get( uint storedId ) => TryGetEntry( storedId, out var e ) ? Encoding.UTF8.GetString( GetBytes( e ) ) : null;

	/// <summary>The text of a real (game-side) id; needs <see cref="IdKey"/> (always known for plain files).</summary>
	public string? GetReal( uint realId )
	{
		if ( IdKey is not uint k ) throw new InvalidOperationException( "IdKey is unknown; call InferIdKey with a plain file first" );
		return Get( realId ^ k );
	}

	/// <summary>The text for a script key hash through the key table, or null.</summary>
	public string? GetByKeyHash( uint keyHash )
	{
		var lo = 0;
		var hi = Keys.Count - 1;
		while ( lo <= hi )
		{
			var mid = ( lo + hi ) >>> 1;
			var h = Keys[mid].Hash;
			if ( h == keyHash ) return Get( Keys[mid].Id );
			if ( h < keyHash ) lo = mid + 1; else hi = mid - 1;
		}
		return null;
	}

	/// <summary>Decodes every string, in table order.</summary>
	public IEnumerable<(uint Id, string Text)> All()
	{
		foreach ( var e in Entries ) yield return (e.Id, Encoding.UTF8.GetString( GetBytes( e ) ));
	}

	/// <summary>
	/// Sets <see cref="IdKey"/> by pairing this file's key table with a plain file's (same key hash, ids differing by one constant XOR).
	/// Returns how many key rows agreed on the winning XOR out of how many hashes the two files share.
	/// </summary>
	public (uint IdKey, int Agree, int Shared) InferIdKey( W3Strings plainReference )
	{
		var theirs = new Dictionary<uint, uint>( plainReference.Keys.Count );
		foreach ( var k in plainReference.Keys ) theirs.TryAdd( k.Hash, k.Id );
		var votes = new Dictionary<uint, int>();
		var shared = 0;
		foreach ( var k in Keys )
		{
			if ( !theirs.TryGetValue( k.Hash, out var other ) ) continue;
			shared++;
			var x = k.Id ^ other;
			votes[x] = votes.GetValueOrDefault( x ) + 1;
		}
		if ( shared == 0 ) throw new InvalidDataException( "the files share no key hash" );
		var best = votes.MaxBy( v => v.Value );
		IdKey = best.Key ^ (plainReference.IdKey ?? 0);
		return (best.Key, best.Value, shared);
	}
}
