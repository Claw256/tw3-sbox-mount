using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>Bucket layout of the string resources (no engine types, so the offline check can use it).</summary>
static class GameDataLayout
{
	/// <summary>A string bucket holds the real ids with the same <c>id &gt;&gt; BucketShift</c>. Bucket files are registered for 0 .. <see cref="MaxBucket"/>; a bucket without strings loads as an empty object.</summary>
	public const int BucketShift = 10;

	/// <summary>Highest bucket registered (real ids up to (MaxBucket + 1) &lt;&lt; BucketShift - 1; the highest real id in the install is 1,486,817 = bucket 1451, checked by <c>data-check</c>).</summary>
	public const int MaxBucket = 1535;
}

/// <summary>Shared state of the data resources: the decoded definition tables and the string tables, each built once on first use.</summary>
sealed class GameDataSource( BundleIndex index, string content0 )
{
	readonly object _lock = new();
	GameDefs? _defs;
	string[]? _languages;
	readonly Dictionary<string, LanguageStrings> _strings = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>All definition tables, base game and dlc, without the New Game+ copies (see docs\GAMEDEFS.md).</summary>
	public GameDefs Defs
	{
		get
		{
			lock ( _lock )
				return _defs ??= GameDefs.Load( index );
		}
	}

	/// <summary>The language codes of the <c>content0\&lt;lang&gt;.w3strings</c> files (file names only).</summary>
	public string[] Languages => _languages ??= System.IO.Directory.Exists( content0 )
		? System.IO.Directory.GetFiles( content0, "*.w3strings" ).Select( p => Path.GetFileNameWithoutExtension( p ).ToLowerInvariant() ).OrderBy( p => p, StringComparer.Ordinal ).ToArray()
		: [];

	/// <summary>JSON of one bucket: <c>{"lang":..,"bucket":..,"shift":..,"strings":{"&lt;real id&gt;":"text"}}</c>.</summary>
	public string StringBucket( string lang, int bucket )
	{
		LanguageStrings table;
		lock ( _lock )
		{
			if ( !_strings.TryGetValue( lang, out table! ) )
				_strings[lang] = table = new LanguageStrings( lang, content0 );
		}

		return DataSerializers.Json( new DataSerializers.StringBucketJson( lang, bucket, GameDataLayout.BucketShift, table.Bucket( bucket ) ) );
	}
}

/// <summary>One language's string table with the real-id buckets indexed (the text of a bucket is decoded only when it is asked for).</summary>
sealed class LanguageStrings
{
	readonly W3Strings _file;
	readonly uint _idKey;
	readonly Dictionary<int, List<W3StringEntry>> _buckets = new();
	readonly object _lock = new();

	public LanguageStrings( string lang, string content0 )
	{
		_file = W3Strings.Load( Path.Combine( content0, lang + ".w3strings" ) );
		if ( _file.Encrypted )
		{
			// The id key is not in the file; the plain Brazilian file shares its key table (docs\FORMATS.md, Strings).
			_file.InferIdKey( W3Strings.Load( Path.Combine( content0, "br.w3strings" ) ) );
		}

		_idKey = _file.IdKey ?? 0;
		foreach ( var e in _file.Entries )
		{
			var realId = e.Id ^ _idKey;
			var bucket = (int)( realId >> GameDataLayout.BucketShift );
			if ( !_buckets.TryGetValue( bucket, out var list ) )
				_buckets[bucket] = list = new();
			list.Add( e );
		}
	}

	/// <summary>The bucket's strings keyed by real id (decimal text); empty when the bucket has none.</summary>
	public Dictionary<string, string> Bucket( int bucket )
	{
		var result = new Dictionary<string, string>();
		if ( !_buckets.TryGetValue( bucket, out var list ) )
			return result;

		lock ( _lock )
			foreach ( var e in list.OrderBy( e => e.Id ^ _idKey ) )
				result[( e.Id ^ _idKey ).ToString()] = System.Text.Encoding.UTF8.GetString( _file.GetBytes( e ) );

		return result;
	}

	/// <summary>Highest real id of the file (for checking <see cref="GameDataLayout.MaxBucket"/>).</summary>
	public uint MaxRealId => _file.Entries.Count == 0 ? 0 : _file.Entries.Max( e => e.Id ^ _idKey );

	public int Count => _file.Entries.Count;
}

