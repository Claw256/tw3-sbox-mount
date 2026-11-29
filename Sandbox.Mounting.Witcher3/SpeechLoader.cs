using System.Globalization;
using Tw3.Archive;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts The Witcher 3 <c>*pc.w3speech</c> voice-over archives (e.g. <c>content\content0\enpc.w3speech</c>) lazily
/// via <see cref="ResourceLoader.ResolveChild"/> at <c>mount://witcher3/speech/&lt;lang&gt;/&lt;stringId&gt;.vsnd</c>.
/// Only the TOC is read on first use; individual <c>.wem</c> voice lines are read and decoded on demand.
/// </summary>
static class SpeechLoader
{
	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static readonly Dictionary<string, SpeechLangLoader> LoadersByLang = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Discovers <c>*pc.w3speech</c> files in <paramref name="content0Dir"/> and registers one lazy parent loader
	/// per language at <c>speech/&lt;lang&gt;</c>.
	/// </summary>
	public static void Register( MountContext context, string content0Dir )
	{
		if ( !System.IO.Directory.Exists( content0Dir ) )
			return;

		var files = System.IO.Directory.GetFiles( content0Dir, "*pc.w3speech" )
			.OrderBy( p => p, StringComparer.OrdinalIgnoreCase )
			.ToArray();

		if ( files.Length == 0 )
			return;

		var registered = new List<string>( files.Length );

		lock ( RegistryLock )
		{
			foreach ( var file in files )
			{
				var stem = System.IO.Path.GetFileNameWithoutExtension( file );
				var lang = stem.EndsWith( "pc", StringComparison.OrdinalIgnoreCase ) && stem.Length > 2
					? stem[..^2].ToLowerInvariant()
					: stem.ToLowerInvariant();

				var loader = new SpeechLangLoader( lang, file ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.Text, $"speech/{lang}", loader );
				LoadersByLang[lang] = loader;
				registered.Add( lang );
			}
		}

		Log.Info( $"Registered speech archives (lazy): {string.Join( ", ", registered )} (mount://witcher3/speech/<lang>/<stringId>.vsnd)" );
	}

	/// <summary>Disposes all opened <see cref="W3Speech"/> handles and clears the language registry.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			foreach ( var loader in LoadersByLang.Values )
				loader.DisposeArchive();

			LoadersByLang.Clear();
		}
	}

	/// <summary>Console command to test loading and decoding a voice line via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_speech_test", Help = "Test loading a Witcher 3 voice line via ResolveChild. Usage: witcher3_speech_test [stringId] [lang]" )]
	public static void SpeechTestCommand( string? stringIdArg = null, string? langArg = null )
	{
		var lang = string.IsNullOrWhiteSpace( langArg ) ? "en" : langArg.Trim().ToLowerInvariant();

		SpeechLangLoader? loader;
		lock ( RegistryLock )
		{
			LoadersByLang.TryGetValue( lang, out loader );
		}

		if ( loader is null )
		{
			Log.Warning( $"[witcher3_speech_test] No speech archive registered for language '{lang}'." );
			return;
		}

		uint stringId;
		if ( string.IsNullOrWhiteSpace( stringIdArg ) )
		{
			var archive = loader.EnsureOpen();
			stringId = archive.FirstStringId;
			if ( stringId == 0 )
			{
				Log.Warning( $"[witcher3_speech_test] Speech archive for '{lang}' is empty." );
				return;
			}
		}
		else if ( !uint.TryParse( stringIdArg.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out stringId ) )
		{
			Log.Warning( $"[witcher3_speech_test] Invalid stringId '{stringIdArg}' (expected unsigned integer)." );
			return;
		}

		var path = $"mount://witcher3/speech/{lang}/{stringId}.vsnd";
		Log.Info( $"[witcher3_speech_test] Loading {path} ..." );

		var sound = SoundFile.Load( path );
		if ( sound is null || !sound.IsValid )
		{
			Log.Warning( $"[witcher3_speech_test] FAILED to load {path}" );
			return;
		}

		// SoundFile.Create() calls g_pSoundSystem.PreloadSound() but leaves the managed VSound_t handle unset
		// until Preload() / LoadAsync() populates it; calling Duration/Rate/Channels before that throws NRE.
		sound.Preload();
		if ( sound.IsLoaded )
			Log.Info( $"[witcher3_speech_test] OK: {path} | duration={sound.Duration:F2}s, rate={sound.Rate} Hz, channels={sound.Channels}, loaded={sound.IsLoaded}" );
		else
			Log.Info( $"[witcher3_speech_test] OK: {path} | valid={sound.IsValid}, validForPlayback={sound.IsValidForPlayback}, loaded={sound.IsLoaded}" );
	}
}

/// <summary>
/// Parent loader for one language's <c>.w3speech</c> archive registered at <c>mount://witcher3/speech/&lt;lang&gt;</c>.
/// Lazily opens the archive TOC on first lookup and resolves <c>&lt;stringId&gt;.vsnd</c> children as <see cref="ResourceType.Sound"/>.
/// </summary>
sealed class SpeechLangLoader( string lang, string filePath ) : ResourceLoader<Witcher3Mount>
{
	static new readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	readonly object _lock = new();
	W3Speech? _archive;

	internal string Lang => lang;

	internal W3Speech EnsureOpen()
	{
		lock ( _lock )
		{
			if ( _archive is not null )
				return _archive;

			_archive = W3Speech.Open( filePath );
			Log.Info( $"Opened {System.IO.Path.GetFileName( filePath )}: {_archive.Count} voice lines (IdKey=0x{_archive.IdKey:X8})" );
			return _archive;
		}
	}

	internal void DisposeArchive()
	{
		lock ( _lock )
		{
			_archive?.Dispose();
			_archive = null;
		}
	}

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Sound;

		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) )
			return null;

		var stem = name;
		if ( stem.EndsWith( ".vsnd", StringComparison.OrdinalIgnoreCase ) )
			stem = stem[..^5];
		else if ( stem.EndsWith( ".wem", StringComparison.OrdinalIgnoreCase ) )
			stem = stem[..^4];

		if ( !uint.TryParse( stem, NumberStyles.None, CultureInfo.InvariantCulture, out var stringId ) )
			return null;

		try
		{
			var archive = EnsureOpen();
			if ( !archive.TryGetEntry( stringId, out var entry ) )
				return null;

			return new SpeechLineLoader( this, entry );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: failed to resolve speech '{lang}/{name}': {ex.Message}" );
			return null;
		}
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "speech_toc", Path );
		var archive = EnsureOpen();
		return $"{lang}: {archive.Count} voice lines ({System.IO.Path.GetFileName( filePath )})";
	}

	protected override void Shutdown() => DisposeArchive();
}

/// <summary>Loads one voice line from a <see cref="SpeechLangLoader"/> and decodes its <c>.wem</c> payload into a <see cref="SoundFile"/>.</summary>
sealed class SpeechLineLoader( SpeechLangLoader langLoader, SpeechEntry entry ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "speech", Path );
		var wem = langLoader.EnsureOpen().ReadWem( entry );
		var sound = WemLoader.DecodeWem( Path, $"speech/{langLoader.Lang}/{entry.StringId}", wem, Host );
		sound?.Preload();
		return sound!;
	}
}
