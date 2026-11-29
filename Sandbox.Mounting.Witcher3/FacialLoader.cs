using System.Globalization;
using System.Text.Json;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts The Witcher 3 facial mimic definitions (<c>.w3fac</c>) and voice-over lipsync animations (<c>*pc.w3speech</c>)
/// lazily via <see cref="ResourceLoader.ResolveChild"/>:
/// <list type="bullet">
///   <item><c>mount://witcher3/data/facial/&lt;pathWithoutExt&gt;.json</c> (301 <c>.w3fac</c> files)</item>
///   <item><c>mount://witcher3/data/facial/index.json</c></item>
///   <item><c>mount://witcher3/data/lipsync/&lt;lang&gt;/&lt;stringId&gt;.json</c> (paired lipsync tracks from <c>*pc.w3speech</c>)</item>
/// </list>
/// </summary>
static class FacialLoader
{
	const string FaceExtension = ".w3fac";
	const string DefaultFaceStem = "characters/models/geralt/head/model/h_01_mg__geralt";
	const uint DefaultLipsyncStringId = 1185686u;

	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static FacialRootLoader? _facialRoot;
	static readonly Dictionary<string, LipsyncLangLoader> LipsyncByLang = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Registers lazy <c>data/facial</c> (<c>.w3fac</c> files from <paramref name="index"/>) and
	/// lazy <c>data/lipsync/&lt;lang&gt;</c> (<c>*pc.w3speech</c> files from <paramref name="content0Dir"/>).
	/// </summary>
	public static void Register( MountContext context, BundleIndex index, string content0Dir )
	{
		var faceEntries = new Dictionary<string, BundleEntry>( StringComparer.OrdinalIgnoreCase );
		var faceStems = new List<string>();

		foreach ( var (path, entry) in index.Files )
		{
			if ( !path.EndsWith( FaceExtension, StringComparison.OrdinalIgnoreCase ) )
				continue;

			var stem = path[..^FaceExtension.Length];
			if ( faceEntries.TryAdd( stem, entry ) )
				faceStems.Add( stem );
		}

		faceStems.Sort( StringComparer.Ordinal );
		var facialRoot = new FacialRootLoader( faceEntries, faceStems ) { Flags = ResourceFlags.DeveloperOnly };

		var registeredLangs = new List<string>();

		lock ( RegistryLock )
		{
			_facialRoot = facialRoot;
			LipsyncByLang.Clear();

			context.Add( ResourceType.Text, "data/facial", facialRoot );
			context.Add( ResourceType.Text, "data/facial/index.json", new DataJsonLoader( facialRoot.BuildIndexJson ) );

			if ( System.IO.Directory.Exists( content0Dir ) )
			{
				var speechFiles = System.IO.Directory.GetFiles( content0Dir, "*pc.w3speech" )
					.OrderBy( p => p, StringComparer.OrdinalIgnoreCase )
					.ToArray();

				foreach ( var file in speechFiles )
				{
					var stem = System.IO.Path.GetFileNameWithoutExtension( file );
					var lang = stem.EndsWith( "pc", StringComparison.OrdinalIgnoreCase ) && stem.Length > 2
						? stem[..^2].ToLowerInvariant()
						: stem.ToLowerInvariant();

					var loader = new LipsyncLangLoader( lang, file, facialRoot.GetStandardTrackNames ) { Flags = ResourceFlags.DeveloperOnly };
					context.Add( ResourceType.Text, $"data/lipsync/{lang}", loader );
					LipsyncByLang[lang] = loader;
					registeredLangs.Add( lang );
				}
			}
		}

		Log.Info(
			$"Registered {faceStems.Count} .w3fac faces (lazy mount://witcher3/data/facial/<pathWithoutExt>.json) " +
			$"and lipsync archives [{string.Join( ", ", registeredLangs )}] (lazy mount://witcher3/data/lipsync/<lang>/<stringId>.json)" );
	}

	/// <summary>Disposes all opened lipsync speech archive handles and clears registries.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			foreach ( var loader in LipsyncByLang.Values )
				loader.DisposeArchive();

			LipsyncByLang.Clear();
			_facialRoot = null;
		}
	}

	/// <summary>
	/// Console command testing both Geralt's <c>.w3fac</c> face definition and a real <c>enpc.w3speech</c> lipsync entry (<c>1185686</c>)
	/// via <see cref="ResourceLoader.ResolveChild"/>.
	/// </summary>
	[ConCmd( "witcher3_facial_test", Help = "Test Geralt's .w3fac and enpc.w3speech lipsync entry 1185686 via ResolveChild. Usage: witcher3_facial_test [faceStem] [stringId] [lang]" )]
	public static async Task FacialTestCommand( string? faceArg = null, string? stringIdArg = null, string? langArg = null )
	{
		var lang = string.IsNullOrWhiteSpace( langArg ) ? "en" : langArg.Trim().ToLowerInvariant();
		var faceStem = NormalizeFaceStem( string.IsNullOrWhiteSpace( faceArg ) ? DefaultFaceStem : faceArg );

		uint stringId = DefaultLipsyncStringId;
		if ( !string.IsNullOrWhiteSpace( stringIdArg ) &&
			!uint.TryParse( stringIdArg.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out stringId ) )
		{
			Log.Warning( $"[witcher3_facial_test] Invalid stringId '{stringIdArg}' (expected unsigned integer)." );
			return;
		}

		FacialRootLoader? facialRoot;
		LipsyncLangLoader? lipsyncLoader;
		lock ( RegistryLock )
		{
			facialRoot = _facialRoot;
			LipsyncByLang.TryGetValue( lang, out lipsyncLoader );
		}

		var mount = Sandbox.Mounting.Directory.Get( "witcher3" );

		// 1. Test .w3fac via ResolveChild
		if ( facialRoot is null )
		{
			Log.Warning( "[witcher3_facial_test] FacialLoader is not registered." );
		}
		else
		{
			var facePath = $"data/facial/{faceStem}.json";
			string? faceJson = null;
			var faceRes = mount?.GetByPath( facePath );
			if ( faceRes is not null )
				faceJson = await faceRes.GetOrCreate() as string;

			if ( string.IsNullOrEmpty( faceJson ) )
				faceJson = facialRoot.ResolveChildForTest( $"{faceStem}.json" )?.LoadJson();

			if ( string.IsNullOrEmpty( faceJson ) )
			{
				Log.Warning( $"[witcher3_facial_test] FAILED to resolve mount://witcher3/{facePath}" );
			}
			else
			{
				using var doc = JsonDocument.Parse( faceJson );
				var root = doc.RootElement;
				var bones = root.TryGetProperty( "boneCount", out var b ) ? b.GetInt32() : 0;
				var tracks = root.TryGetProperty( "trackNames", out var t ) && t.ValueKind == JsonValueKind.Array ? t.GetArrayLength() : 0;
				var poses = root.TryGetProperty( "mimicPoseCount", out var p ) ? p.GetInt32() : 0;
				Log.Info( $"[witcher3_facial_test] FACE OK: mount://witcher3/{facePath} ({faceJson.Length} chars) | bones={bones}, tracks={tracks}, mimicPoses={poses}" );
			}
		}

		// 2. Test .w3speech lipsync via ResolveChild
		if ( lipsyncLoader is null )
		{
			Log.Warning( $"[witcher3_facial_test] No lipsync archive registered for language '{lang}'." );
		}
		else
		{
			var lipPath = $"data/lipsync/{lang}/{stringId}.json";
			string? lipJson = null;
			var lipRes = mount?.GetByPath( lipPath );
			if ( lipRes is not null )
				lipJson = await lipRes.GetOrCreate() as string;

			if ( string.IsNullOrEmpty( lipJson ) )
				lipJson = lipsyncLoader.ResolveChildForTest( $"{stringId}.json" )?.LoadJson();

			if ( string.IsNullOrEmpty( lipJson ) )
			{
				Log.Warning( $"[witcher3_facial_test] FAILED to resolve mount://witcher3/{lipPath}" );
			}
			else
			{
				using var doc = JsonDocument.Parse( lipJson );
				var root = doc.RootElement;
				var dur = root.TryGetProperty( "duration", out var d ) ? d.GetSingle() : 0f;
				var fps = root.TryGetProperty( "framesPerSecond", out var f ) ? f.GetSingle() : 0f;
				var frames = root.TryGetProperty( "numFrames", out var nf ) ? nf.GetInt32() : 0;
				var totalTracks = root.TryGetProperty( "floatTrackCount", out var ft ) ? ft.GetInt32() : 0;
				var activeTracks = root.TryGetProperty( "activeTrackCount", out var at ) ? at.GetInt32() : 0;
				Log.Info(
					$"[witcher3_facial_test] LIPSYNC OK: mount://witcher3/{lipPath} ({lipJson.Length} chars) | " +
					$"duration={dur:F3}s, fps={fps:F2}, frames={frames}, floatTracks={totalTracks}, active={activeTracks}" );
			}
		}
	}

	internal static string NormalizeFaceStem( string raw )
	{
		var s = raw.Trim().Replace( '\\', '/' );
		const string mountPrefix = "mount://witcher3/";
		if ( s.StartsWith( mountPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[mountPrefix.Length..];
		const string dataPrefix = "data/facial/";
		if ( s.StartsWith( dataPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[dataPrefix.Length..];
		if ( s.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			s = s[..^5];
		if ( s.EndsWith( FaceExtension, StringComparison.OrdinalIgnoreCase ) )
			s = s[..^FaceExtension.Length];
		return s.Trim( '/' );
	}
}

/// <summary>Lazy parent loader at <c>mount://witcher3/data/facial</c> resolving <c>.w3fac</c> files as JSON.</summary>
sealed class FacialRootLoader( Dictionary<string, BundleEntry> entriesByStem, List<string> sortedStems ) : ResourceLoader<Witcher3Mount>
{
	readonly object _trackLock = new();
	IReadOnlyList<string>? _standardTrackNames;
	string? _cachedIndexJson;

	internal string BuildIndexJson()
		=> _cachedIndexJson ??= JsonSerializer.Serialize( new { kind = "facial", count = sortedStems.Count, paths = sortedStems } );

	/// <summary>Lazily reads the 148 standard facial float track names from the first available <c>.w3fac</c>.</summary>
	internal IReadOnlyList<string>? GetStandardTrackNames()
	{
		lock ( _trackLock )
		{
			if ( _standardTrackNames is not null )
				return _standardTrackNames;

			if ( sortedStems.Count == 0 )
				return null;

			try
			{
				var entry = entriesByStem[sortedStems[0]];
				_standardTrackNames = W3Facial.ParseFace( entry.Bundle.Read( entry ) ).TrackNames;
			}
			catch
			{
				_standardTrackNames = Array.Empty<string>();
			}

			return _standardTrackNames;
		}
	}

	internal FacialChildLoader? ResolveChildForTest( string name )
		=> ResolveChild( name, out _ ) as FacialChildLoader;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrWhiteSpace( name ) )
			return null;

		var trimmed = name.Trim().Replace( '\\', '/' ).Trim( '/' );
		if ( trimmed.Equals( "index.json", StringComparison.OrdinalIgnoreCase ) )
			return new DataJsonLoader( BuildIndexJson );

		var stem = FacialLoader.NormalizeFaceStem( trimmed );
		if ( !entriesByStem.TryGetValue( stem, out var entry ) )
			return null;

		return new FacialChildLoader( entry );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "facial_index", Path );
		return BuildIndexJson();
	}
}

/// <summary>Lazy child loader that decodes one <c>.w3fac</c> face definition to JSON on demand.</summary>
sealed class FacialChildLoader( BundleEntry entry ) : ResourceLoader<Witcher3Mount>
{
	internal string LoadJson()
	{
		var raw = entry.Bundle.Read( entry );
		return W3Facial.ParseFace( raw ).ToJson();
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "facial", Path );
		return LoadJson();
	}
}

/// <summary>
/// Lazy parent loader at <c>mount://witcher3/data/lipsync/&lt;lang&gt;</c> backed by a <c>*pc.w3speech</c> archive.
/// Resolves <c>&lt;stringId&gt;.json</c> children by reading and decoding the paired lipsync payload at
/// <see cref="SpeechEntry.Cr2wOffset"/> / <see cref="SpeechEntry.Cr2wSize"/>.
/// </summary>
sealed class LipsyncLangLoader( string lang, string filePath, Func<IReadOnlyList<string>?> getTrackNames ) : ResourceLoader<Witcher3Mount>
{
	static new readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	readonly object _lock = new();
	W3Speech? _archive;
	FileStream? _stream;

	internal (W3Speech Archive, FileStream Stream) EnsureOpen()
	{
		lock ( _lock )
		{
			if ( _archive is not null && _stream is not null )
				return (_archive, _stream);

			_archive = W3Speech.Open( filePath );
			_stream = new FileStream( filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.RandomAccess );
			Log.Info( $"Opened {System.IO.Path.GetFileName( filePath )} for lipsync: {_archive.Count} entries" );
			return (_archive, _stream);
		}
	}

	internal byte[] ReadLipsyncBlob( SpeechEntry entry )
	{
		if ( entry.Cr2wSize <= 0 )
			throw new InvalidDataException( $"{filePath}: speech entry {entry.StringId} has no lipsync payload" );

		var (_, stream) = EnsureOpen();
		var handle = stream.SafeFileHandle;
		var buffer = new byte[checked((int)entry.Cr2wSize)];
		var total = 0;

		while ( total < buffer.Length )
		{
			var n = RandomAccess.Read( handle, buffer.AsSpan( total ), entry.Cr2wOffset + total );
			if ( n == 0 )
				throw new EndOfStreamException( $"{filePath}: unexpected EOF reading lipsync {entry.StringId}" );
			total += n;
		}

		return buffer;
	}

	internal IReadOnlyList<string>? GetTrackNames() => getTrackNames();

	internal void DisposeArchive()
	{
		lock ( _lock )
		{
			_stream?.Dispose();
			_stream = null;
			_archive?.Dispose();
			_archive = null;
		}
	}

	internal LipsyncChildLoader? ResolveChildForTest( string name )
		=> ResolveChild( name, out _ ) as LipsyncChildLoader;

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Text;
		if ( string.IsNullOrWhiteSpace( name ) || name.Contains( '/' ) )
			return null;

		var stem = name.Trim();
		if ( stem.EndsWith( ".json", StringComparison.OrdinalIgnoreCase ) )
			stem = stem[..^5];

		if ( !uint.TryParse( stem, NumberStyles.None, CultureInfo.InvariantCulture, out var stringId ) )
			return null;

		try
		{
			var (archive, _) = EnsureOpen();
			if ( !archive.TryGetEntry( stringId, out var entry ) || entry.Cr2wSize <= 0 )
				return null;

			return new LipsyncChildLoader( this, entry );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: failed to resolve lipsync '{lang}/{name}': {ex.Message}" );
			return null;
		}
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "lipsync_toc", Path );
		var (archive, _) = EnsureOpen();
		return JsonSerializer.Serialize( new { lang, count = archive.Count, firstStringId = archive.FirstStringId } );
	}

	protected override void Shutdown() => DisposeArchive();
}

/// <summary>Lazy child loader that decodes one <c>.w3speech</c> lipsync payload to JSON on demand.</summary>
sealed class LipsyncChildLoader( LipsyncLangLoader parent, SpeechEntry entry ) : ResourceLoader<Witcher3Mount>
{
	internal string LoadJson()
	{
		var blob = parent.ReadLipsyncBlob( entry );
		var lipsync = W3Facial.ParseLipsync( blob );
		return lipsync.ToJson( parent.GetTrackNames() );
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "lipsync", Path );
		return LoadJson();
	}
}
