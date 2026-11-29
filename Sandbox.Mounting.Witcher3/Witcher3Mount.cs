using Tw3.Archive;
using Tw3.Audio;
using Tw3.Formats;
using Tw3.ShaderGen;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// A mounting implementation for The Witcher 3: Wild Hunt (Remastered).
/// Reads the player's own install; nothing is copied or redistributed.
/// </summary>
public class Witcher3Mount : BaseGameMount
{
	public override string Ident => "witcher3";
	public override string Title => "The Witcher 3";

	const long AppId = 292030;

	public override long? SteamAppId => AppId;

	static Witcher3Mount? _activeInstance;

	string? _root;
	BundleIndex? _index;
	TextureCache? _textures;
	SoundCache? _sounds;
	CodebookLibrary? _codebooks;
	RuntimeShaderCache? _shaders;
	RuntimeShaderBridge? _shaderBridge;
	long _mountElapsedMs;

	/// <summary>Elapsed wall-clock time of the most recent <see cref="Mount"/> call in milliseconds.</summary>
	public long MountElapsedMs => _mountElapsedMs;

	/// <summary>Physical install directory of The Witcher 3, or null if not initialized.</summary>
	public string? InstallRoot => _root;

	public BundleIndex Index => _index ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );
	public TextureCache Textures => _textures ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );
	public SoundCache Sounds => _sounds ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );

	/// <summary>Runtime shader compiler and local <c>.shader_c</c> cache manager.</summary>
	public RuntimeShaderCache Shaders => _shaders ??= new RuntimeShaderCache();

	/// <summary>Lazy DXIL shader cache + in-process <c>ShaderGenerator</c> bridge.</summary>
	public RuntimeShaderBridge ShaderBridge => _shaderBridge ??= new RuntimeShaderBridge( this );
	RigLibrary? _rigs;

	/// <summary>Every .w2rig, parsed on first use (417 small files), for the skeletons of skinned meshes.</summary>
	public RigLibrary Rigs => _rigs ??= new RigLibrary( Index );

	TextureCacheEntry? _arrayBlobEntry;
	byte[]? _arrayBlob;

	/// <summary>All pixels of an array texture (every slice, every mip). The last one read is kept, since the slices of one array are loaded one after another.</summary>
	public byte[] ArrayPixels( TextureCacheEntry entry )
	{
		if ( _arrayBlob is null || !ReferenceEquals( _arrayBlobEntry, entry ) )
		{
			_arrayBlob = Textures.ReadPixels( entry );
			_arrayBlobEntry = entry;
		}

		return _arrayBlob;
	}

	List<(string Directory, BundleEntry Entry)>? _worldFiles;
	readonly Dictionary<string, W2WorldTerrain> _terrains = new();


	readonly Dictionary<string, (string? Diffuse, string? Normal)> _groundArrays = new();

	/// <summary>
	/// The ground diffuse and normal texture arrays of the world a tile belongs to: the "diffuse" and "normal" CTextureArray imports of the world's own terrain_material.w2mg
	/// (next to the .w2w), as depot paths (null when absent).
	/// </summary>
	public (string? Diffuse, string? Normal) GroundArraysFor( string tilePath )
	{
		_worldFiles ??= Index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( f => (Directory: f.Key[..(f.Key.LastIndexOf( '/' ) + 1)], Entry: f.Value) ).ToList();
		var owner = _worldFiles.Where( w => tilePath.StartsWith( w.Directory, StringComparison.OrdinalIgnoreCase ) ).OrderByDescending( w => w.Directory.Length ).FirstOrDefault();
		if ( owner.Entry is null )
			return (null, null);

		if ( _groundArrays.TryGetValue( owner.Directory, out var known ) )
			return known;

		string? diffuse = null, normal = null;
		if ( Index.TryGet( owner.Directory + "terrain_material.w2mg", out var graph ) )
		{
			var file = Tw3.CR2W.Cr2wFile.Parse( graph.Bundle.Read( graph ) );
			foreach ( var chunk in file.Chunks.Where( c => c.TypeName == "CMaterialParameterTextureArray" ) )
			{
				var tree = Tw3.CR2W.Cr2wReader.ReadChunk( file, chunk, out _ );
				if ( tree.Get( "parameterName" ) is Tw3.CR2W.Cr2wScalar { Text: "diffuse" or "normal" } && tree.Get( "texture" ) is Tw3.CR2W.Cr2wScalar { Integer: < 0 and var handle } && -handle <= file.Imports.Count )
				{
					var path = BundleIndex.NormalizePath( file.Imports[(int)(-handle - 1)].Path );
					if ( tree.Get( "parameterName" ) is Tw3.CR2W.Cr2wScalar { Text: "diffuse" } )
						diffuse = path;
					else
						normal = path;
				}
			}
		}

		return _groundArrays[owner.Directory] = (diffuse, normal);
	}
	/// <summary>The terrain parameters of the world a tile belongs to: the .w2w in the nearest enclosing folder of the tile (levels/prolog_village/prolog_village.w2w for levels/prolog_village/terrain_tiles/...). Parsed on first use.</summary>
	public W2WorldTerrain? TerrainFor( string tilePath )
	{
		_worldFiles ??= Index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( f => (Directory: f.Key[..(f.Key.LastIndexOf( '/' ) + 1)], Entry: f.Value) ).ToList();
		var owner = _worldFiles.Where( w => tilePath.StartsWith( w.Directory, StringComparison.OrdinalIgnoreCase ) ).OrderByDescending( w => w.Directory.Length ).FirstOrDefault();
		if ( owner.Entry is null )
			return null;

		if ( !_terrains.TryGetValue( owner.Directory, out var terrain ) )
			_terrains[owner.Directory] = terrain = W2World.Parse( owner.Entry.Bundle.Read( owner.Entry ) ).Terrain;

		return terrain;
	}

	public CodebookLibrary Codebooks => _codebooks ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );

	CollisionCache? _collisions;
	bool _collisionsTried;
	readonly object _collisionsLock = new();

	/// <summary>
	/// content0/collision.cache (docs\COLLISION_CACHE.md): opened on first use, from whichever loading thread asks first. Only the name and entry tables are read here
	/// (13,363 entries); payloads are inflated per model by <see cref="CacheCollision"/>. Null when the file is missing or does not open (meshes then use convex decomposition).
	/// </summary>
	public CollisionCache? Collisions
	{
		get
		{
			lock ( _collisionsLock )
			{
				if ( _collisionsTried || _root is null )
					return _collisions;

				_collisionsTried = true;
				try
				{
					var path = Path.Combine( Content0Dir, "collision.cache" );
					if ( File.Exists( path ) )
					{
						_collisions = CollisionCache.Open( path );
						Log.Info( $"collision.cache: {_collisions.Entries.Count} entries" );
					}
					else
						Log.Warning( $"no collision.cache at {path}; meshes use convex decomposition" );
				}
				catch ( Exception ex )
				{
					Log.Warning( $"collision.cache did not open: {ex.Message}; meshes use convex decomposition" );
				}

				return _collisions;
			}
		}
	}

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		var fs = context.GetFileSystem( AppId );
		if ( fs is null )
			return;

		// BaseFileSystem.GetFullPath returns null when LocalFileSystem is wrapped in ReadOnlyFileSystem (s&box Nov 26 mount change);
		// fall back to resolving the physical install root from a known file's FileStream.Name.
		_root = fs.GetFullPath( "" );
		if ( _root is null && fs.FileExists( "content/content0/texture.cache" ) )
		{
			using var stream = fs.OpenRead( "content/content0/texture.cache" );
			if ( stream is FileStream fileStream )
				_root = Path.GetFullPath( Path.Combine( Path.GetDirectoryName( fileStream.Name )!, "..", ".." ) );
		}

		if ( _root is null )
			return;

		IsInstalled = System.IO.Directory.Exists( Content0Dir );
	}

	string Content0Dir => Path.Combine( _root!, "content", "content0" );

	protected override Task Mount( MountContext context )
	{
		var mountTimer = System.Diagnostics.Stopwatch.StartNew();

		// Reads only the bundle TOCs (~366k entries) and the texture.cache tables, never payloads.
		_index = BundleIndex.Open( Path.Combine( Content0Dir, "bundles" ) );
		Log.Info( $"Indexed {_index.Files.Count} files in {_index.Bundles.Count} bundles ({_index.DuplicateCount} duplicates)" );

		_textures = TextureCache.Open( Path.Combine( Content0Dir, "texture.cache" ) );

		// Debug switch: %TEMP%\tw3_groups.txt may list the groups to register (tex,snd,mesh,anim,ter,xml), models to show in player-facing lists
		// ("show:<path prefix>", or "meshall") and "trace" to log every resource load. Without the file everything registers and no model is listed.
		var groups = ReadGroups();
		if ( groups is not null )
			Log.Info( $"Debug switch %TEMP%\\tw3_groups.txt: {string.Join( ",", groups )}" );

		int flat = 0, cubes = 0, arrays = 0, skipped = 0;
		for ( var i = 0; i < _textures.Entries.Count && Has( groups, "tex" ); i++ )
		{
			var entry = _textures.Entries[i];
			var kind = TextureLayout.Classify( entry );

			switch ( kind )
			{
				case TextureKind.Texture2D: flat++; break;
				case TextureKind.Cube: cubes++; break;
				case TextureKind.Array: arrays++; break;
				default: skipped++; continue;
			}

			context.Add( ResourceType.Texture, _textures.Paths[i], new CachedTextureLoader( entry, kind ) );
			if ( kind == TextureKind.Array )
				for ( var slice = 0; slice < entry.SliceCount; slice++ )
					context.Add( ResourceType.Texture, $"{_textures.Paths[i]}.slice{slice}", new ArraySliceLoader( entry, slice ) );
		}

		// An .xbm in a bundle is just a header when texture.cache holds its pixels (it is already registered above
		// under the same path); otherwise the pixels are inline in the xbm itself.
		var cached = new HashSet<string>( _textures.Entries.Select( e => BundleIndex.NormalizePath( e.Name ) ), StringComparer.OrdinalIgnoreCase );
		var inline = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !Has( groups, "tex" ) || !path.EndsWith( ".xbm", StringComparison.OrdinalIgnoreCase ) || cached.Contains( path ) )
				continue;

			context.Add( ResourceType.Texture, path, new InlineXbmLoader( file ) );
			inline++;
		}

		Log.Info( $"Registered textures: {flat} 2D, {cubes} cube, {arrays} array from texture.cache ({skipped} unsupported), {inline} inline .xbm" );

		if ( Has( groups, "tex" ) )
			SwfLoader.Register( context, this );

		if ( Has( groups, "snd" ) )
		{
			RegisterSounds( context );
			AudioEventLoader.Register( context, this );
			SpeechLoader.Register( context, Content0Dir );
		}

		// Static meshes: one lazy Model loader per .w2mesh (skinned and position-only meshes register too and fail when loaded).
		var meshes = 0;
		var spawnable = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !Has( groups, "mesh" ) || !path.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) )
				continue;

			var listed = IsSpawnable( path );
			context.Add( ResourceType.Model, path, new MeshLoader( file ) { Flags = listed ? 0 : ResourceFlags.DeveloperOnly } );
			meshes++;
			if ( listed )
				spawnable++;
		}

		Log.Info( $"Registered {meshes} .w2mesh models ({spawnable} listed in game, the rest are developer-only; they load by path)" );

		// Animation sets: a skeleton plus animations, no geometry (for skinned parts to bone-merge onto).
		var anims = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !Has( groups, "anim" ) || !path.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new AnimLoader( file ) { Flags = ResourceFlags.DeveloperOnly } );
			anims++;
		}

		Log.Info( $"Registered {anims} .w2anims models" );

		// Terrain tiles: one model per .w2ter with the tile's vertices in world space.
		var tiles = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !Has( groups, "ter" ) || !path.EndsWith( ".w2ter", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new TerrainTileLoader( file ) { Flags = ResourceFlags.DeveloperOnly } );
			tiles++;
		}

		Log.Info( $"Registered {tiles} .w2ter terrain tiles" );

		// World object placement: lazy prefabs per terrain tile (docs\PLACEMENT.md); the "noplace" debug switch leaves them out.
		if ( !Switch( "noplace" ) )
			WorldPlacement.Register( context, _index );

		// SpeedTree trees as models (docs\SPEEDTREE.md).
		if ( Has( groups, "mesh" ) )
			SrtModels.Register( context, _index );
		// Per-object foliage prefabs: debug only (124,816 GameObjects in White Orchard); the game draws foliage instanced from data/foliage.
		if ( Has( groups, "mesh" ) && Switch( "foliageprefabs" ) )
			FoliagePlacement.Register( context, _index );

		// Character prefabs per entity template (docs\CHARACTERS.md); the "nochars" debug switch leaves them out.
		if ( !Switch( "nochars" ) )
			CharacterService.Register( context, _index );

		// Native s&box mount weapons and combat items (BaseCombatWeapon / BaseInventoryItem / PrefabBuilder); "noweapons" leaves them out.
		if ( Has( groups, "mesh" ) && !Switch( "noweapons" ) )
			WeaponLoader.Register( context, this );

		// Phase 1 test registration: the 220 files in xml.bundle, as plain text.
		var xml = _index.Bundles.FirstOrDefault( b => Path.GetFileName( b.Path ).Equals( "xml.bundle", StringComparison.OrdinalIgnoreCase ) );
		if ( xml is not null && Has( groups, "xml" ) )
		{
			foreach ( var entry in xml.Entries )
				context.Add( ResourceType.Text, BundleIndex.NormalizePath( entry.Name ), new BundleTextLoader( entry ) );
		}

		// Gameplay data as lazily generated json text: mount://witcher3/data/... (docs\GAMEDATA.md).
		if ( Has( groups, "data" ) )
			GameData.Register( context, _index, Content0Dir );

		// Environment (sun / sky / fog by time of day) per world: mount://witcher3/data/env/<world>.json (docs\ENVIRONMENT.md).
		EnvData.Register( context, _index );

		// NPC spawn candidates per world: mount://witcher3/data/npcs/<world>.json, decoded on first load (docs\NPCS.md).
		if ( Has( groups, "data" ) )
			NpcData.Register( context, _index );

		// Placed light sources per world: mount://witcher3/data/lights/<world>.json, decoded on first load (docs\LIGHTS.md).
		if ( Has( groups, "data" ) )
			LightData.Register( context, _index );

		// Foliage (trees) instances per world for the game's instanced renderer: mount://witcher3/data/foliage/<world>.json, decoded on first load (docs\SPEEDTREE.md).
		if ( Has( groups, "data" ) )
			FoliageData.Register( context, _index );

		// Grass instances per world from .flyr cells: mount://witcher3/data/grass/<world>.json, decoded on first load.
		if ( Has( groups, "data" ) )
			GrassData.Register( context, _index );

		// Water plane / local water shapes per world: mount://witcher3/data/water/<world>.json, decoded on first load.
		if ( Has( groups, "data" ) )
		{
			WaterData.Register( context, _index );
			InteractablesLoader.Register( context, _index );
			CommunityLoader.Register( context, _index );
			NavData.Register( context, _index );
			ParticleLoader.Register( context, _index );
			FacialLoader.Register( context, _index, Content0Dir );
			AnimEventsLoader.Register( context, _index );
			SurfaceLoader.Register( context, this );
		}

		// Runtime-compiled water, sky, and cloud materials: mount://witcher3/materials/water/*, mount://witcher3/materials/sky/*.
		SkyMaterialData.Register( context );

		// Non-blocking async shader prewarming: mount://witcher3/data/prewarm/<world>.json and core.json.
		ShaderPrewarmLoader.Register( context );

		// Clip data per animation set: mount://witcher3/clips/<set>.clips, binary (docs\CLIPDATA.md).
		if ( Has( groups, "anim" ) )
		{
			ClipDataLoader.Register( context, _index );
			NativeAnimLoader.Register( context, this );
		}

		mountTimer.Stop();
		_mountElapsedMs = mountTimer.ElapsedMilliseconds;
		_activeInstance = this;
		IsMounted = true;
		return Task.CompletedTask;
	}

	static HashSet<string>? ReadGroups()
	{
		try
		{
			var file = Path.Combine( Path.GetTempPath(), "tw3_groups.txt" );
			if ( !File.Exists( file ) )
				return null;

			var set = new HashSet<string>( File.ReadAllText( file ).Split( new[] { ',', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries ), StringComparer.OrdinalIgnoreCase );
			_switches = set;
			_trace = set.Contains( "trace" );

			// "show:" and "trace" entries alone must not switch every group off.
			return set.Overlaps( new[] { "tex", "snd", "mesh", "anim", "ter", "xml" } ) ? set : null;
		}
		catch ( Exception )
		{
			return null;
		}
	}

	static bool Has( HashSet<string>? groups, string name ) => groups is null || groups.Contains( name );

	static bool _trace;

	/// <summary>Console variable controlling instanced rendering for repeated world placement props (1 = instanced, 0 = individual GameObjects).</summary>
	[ConVar( "witcher3_placeinstanced", Help = "Use instanced rendering for repeated world placement props (1 = instanced, 0 = individual GameObjects)." )]
	public static bool PlaceInstanced { get; set; } = true;

	/// <summary>Console variable enabling resource load tracing to <c>%TEMP%\tw3_loads.txt</c>.</summary>
	[ConVar( "witcher3_trace", Help = "Log every Witcher 3 resource load to %TEMP%\\tw3_loads.txt." )]
	public static bool TraceLoads { get; set; } = false;

	internal const string IdleShaderProgress = "idle|0|0|0|0|0|";
	static int _prewarmActive;

	/// <summary>
	/// Live shader prewarm and runtime compilation progress readable from whitelisted game code via
	/// <c>ConsoleSystem.GetValue("witcher3_shader_progress", "")</c>.
	/// Format: <c>{state}|{done}|{total}|{cached}|{compiled}|{failed}|{currentShader}</c>.
	/// </summary>
	[ConVar( "witcher3_shader_progress", Help = "Live Witcher 3 shader prewarm/compile progress: state|done|total|cached|compiled|failed|currentShader" )]
	public static string ShaderProgress { get; set; } = IdleShaderProgress;

	/// <summary>True while an explicit <see cref="ShaderPrewarmLoader"/> run is actively driving <see cref="ShaderProgress"/>.</summary>
	internal static bool IsPrewarming => Volatile.Read( ref _prewarmActive ) > 0;

	internal static void EnterPrewarm() => Interlocked.Increment( ref _prewarmActive );

	internal static void ExitPrewarm() => Interlocked.Decrement( ref _prewarmActive );

	internal static void SetShaderProgress( string state, int done, int total, int cached, int compiled, int failed, string currentShader )
	{
		var clean = string.IsNullOrEmpty( currentShader )
			? string.Empty
			: currentShader.Replace( '|', '_' ).Replace( '\r', ' ' ).Replace( '\n', ' ' ).Trim();
		ShaderProgress = $"{state}|{done}|{total}|{cached}|{compiled}|{failed}|{clean}";
	}

	/// <summary>Prints current shader prewarm progress, cached/compiled/failed counts, and active shader.</summary>
	[ConCmd( "witcher3_prewarm_status", Help = "Print Witcher 3 shader prewarm progress, cached/compiled/failed counts, and current shader." )]
	public static void PrewarmStatusCommand()
	{
		var raw = ShaderProgress ?? IdleShaderProgress;
		var parts = raw.Split( '|' );
		var state = parts.Length > 0 ? parts[0] : "idle";
		var done = parts.Length > 1 ? parts[1] : "0";
		var total = parts.Length > 2 ? parts[2] : "0";
		var cached = parts.Length > 3 ? parts[3] : "0";
		var compiled = parts.Length > 4 ? parts[4] : "0";
		var failed = parts.Length > 5 ? parts[5] : "0";
		var current = parts.Length > 6 ? parts[6] : string.Empty;

		var shaders = _activeInstance?._shaders;
		var cacheSummary = shaders is not null
			? $" | sessionCache: tracked={shaders.TrackedCount}, cached={shaders.CachedCount}, compiled={shaders.CompiledCount}, failed={shaders.FailedCount}"
			: string.Empty;

		StaticLog.Info(
			$"[witcher3_prewarm_status] state={state} progress={done}/{total} " +
			$"cached={cached} compiled={compiled} failed={failed} current={(string.IsNullOrEmpty( current ) ? "(none)" : current)}{cacheSummary}" );
	}

	/// <summary>Prints Witcher 3 mount status, cache counts, active switches, and DXC disassembler availability.</summary>
	[ConCmd( "witcher3_status", Help = "Print Witcher 3 mount status, caches, and DXC disassembler availability." )]
	public static void StatusCommand()
	{
		var mount = _activeInstance;
		if ( mount is null || !mount.IsMounted )
		{
			StaticLog.Info( "Witcher 3 mount: not mounted." );
			return;
		}

		var dxcAvailable = DxcDisassembler.IsAvailable( mount._root );
		var dxcPath = DxcDisassembler.LoadedLibraryPath ?? "(not loaded)";
		var shaders = mount._shaders;
		var switches = _switches is { Count: > 0 } ? string.Join( ", ", _switches ) : "(none)";

		StaticLog.Info(
			$"Witcher 3 mount: mounted ({mount._root})\n" +
			$"  Bundles: {mount._index?.Bundles.Count ?? 0} ({mount._index?.Files.Count ?? 0} files), Textures: {mount._textures?.Entries.Count ?? 0}, Sounds: {mount._sounds?.Entries.Count ?? 0}\n" +
			$"  Caches: rigs={(mount._rigs is not null ? "loaded" : "idle")}, worlds={mount._worldFiles?.Count ?? 0}, terrains={mount._terrains.Count}, groundArrays={mount._groundArrays.Count}, collisions={mount._collisions?.Entries.Count ?? 0}\n" +
			$"  DXC Disassembler: {(dxcAvailable ? $"available ({dxcPath})" : "unavailable")}\n" +
			$"  RuntimeShaderCache: tracked={shaders?.TrackedCount ?? 0}, cached={shaders?.CachedCount ?? 0}, compiled={shaders?.CompiledCount ?? 0}, failed={shaders?.FailedCount ?? 0}, dir={shaders?.CacheDirectory ?? "(not initialized)"}\n" +
			$"  ConVars: witcher3_placeinstanced={PlaceInstanced}, witcher3_trace={TraceLoads} | tw3_groups.txt: {switches}" );
	}

	/// <summary>Prints Witcher 3 mount performance statistics: mount elapsed time, shader cache stats, collision cache count, and managed memory.</summary>
	[ConCmd( "witcher3_perf", Help = "Print Witcher 3 mount performance stats (MountMs, RuntimeShaderCache, CollisionCache, managed memory)." )]
	public static void PerfCommand()
	{
		var mount = _activeInstance;
		if ( mount is null || !mount.IsMounted )
		{
			StaticLog.Info( "Witcher 3 mount: not mounted." );
			return;
		}

		var shaders = mount._shaders;
		var cached = shaders?.CachedCount ?? 0;
		var compiled = shaders?.CompiledCount ?? 0;
		var failed = shaders?.FailedCount ?? 0;
		var collisions = mount._collisions?.Entries.Count ?? 0;
		var managedBytes = GC.GetTotalMemory( false );
		var managedMb = managedBytes / (1024.0 * 1024.0);

		StaticLog.Info(
			$"[witcher3_perf] MountMs={mount._mountElapsedMs}ms | " +
			$"RuntimeShaderCache: cached={cached}, compiled={compiled}, failed={failed} | " +
			$"CollisionCache={collisions} | " +
			$"ManagedMemory={managedMb:F2} MB ({managedBytes:N0} bytes)" );
	}

	/// <summary>A debug switch from %TEMP%\tw3_groups.txt (crash bisect: "stockshader", "onelod", "notex") or matching native ConVar.</summary>
	internal static bool Switch( string name )
	{
		if ( name.Equals( "noplaceinstanced", StringComparison.OrdinalIgnoreCase ) && !PlaceInstanced )
			return true;

		return _switches?.Contains( name ) == true;
	}

	static readonly Sandbox.Diagnostics.Logger StaticLog = new( "witcher3" );

	static int? _streamLimit;

	/// <summary>
	/// The engine's texture streaming limit (r_texture_stream_max_resolution) for the player's Texture Quality: Low 1024, Medium 2048, High 4096, Ultra 4096 (unlimited in the engine, but
	/// no texture here is bigger). Game code cannot read that engine variable, so the setting comes from sbox\config\video.json (value "texture.quality": 0 Low, 1 Medium, 2 High, 3 Ultra).
	/// Falls back to 2048, the largest size measured safe, when the file cannot be read.
	/// </summary>
	internal static int StreamLimit => _streamLimit ??= ReadStreamLimit();

	static int ReadStreamLimit()
	{
		var candidates = new List<string>();
		try
		{
			// The mount sits in sbox\mount\witcher3\; the engine's working folder is the sbox root.
			var assembly = typeof( Witcher3Mount ).Assembly.Location;
			if ( !string.IsNullOrEmpty( assembly ) )
				candidates.Add( System.IO.Path.GetFullPath( System.IO.Path.Combine( System.IO.Path.GetDirectoryName( assembly )!, "..", "..", "config", "video.json" ) ) );
		}
		catch ( Exception ) { }

		candidates.Add( System.IO.Path.Combine( Environment.CurrentDirectory, "config", "video.json" ) );
		candidates.Add( System.IO.Path.GetFullPath( System.IO.Path.Combine( AppContext.BaseDirectory, "..", "..", "config", "video.json" ) ) );

		foreach ( var file in candidates )
		{
			try
			{
				if ( !File.Exists( file ) )
					continue;

				using var json = System.Text.Json.JsonDocument.Parse( File.ReadAllText( file ) );
				if ( json.RootElement.TryGetProperty( "texture.quality", out var setting ) && setting.TryGetProperty( "Value", out var value ) && int.TryParse( value.GetString(), out var quality ) )
				{
					var limit = quality switch { <= 0 => 1024, 1 => 2048, _ => 4096 };
					StaticLog.Info( $"Texture Quality {quality} ({file}): textures are capped at {limit} px" );
					return limit;
				}
			}
			catch ( Exception ex )
			{
				StaticLog.Warning( $"Could not read {file}: {ex.Message}" );
			}
		}

		StaticLog.Info( "Texture Quality unknown: textures are capped at 2048 px" );
		return 2048;
	}

	/// <summary>The N of a "name=N" debug switch, or null.</summary>
	internal static int? SwitchValue( string name ) => _switches?.Select( s => s.Split( '=' ) ).Where( p => p.Length == 2 && p[0].Equals( name, StringComparison.OrdinalIgnoreCase ) && int.TryParse( p[1], out _ ) ).Select( p => (int?)int.Parse( p[1] ) ).FirstOrDefault();
	static HashSet<string>? _switches;

	/// <summary>Debug ("trace" in the switch file or witcher3_trace ConVar): appends every resource load to %TEMP%\tw3_loads.txt before it starts, so the last line survives a GPU crash.</summary>
	internal static void Trace( string kind, string path )
	{
		if ( !_trace && !TraceLoads )
			return;

		try { File.AppendAllText( System.IO.Path.Combine( System.IO.Path.GetTempPath(), "tw3_loads.txt" ), $"{DateTime.Now:HH:mm:ss.fff} {kind} {path}{Environment.NewLine}" ); }
		catch ( Exception ) { }
	}

	/// <summary>
	/// Models a player-facing list (the Sandbox spawn menu, the Mounts tab) may show: none by default. Opening that menu with the mount's models listed
	/// hung the GPU (VK_ERROR_DEVICE_LOST, an invalid write at address 0; once a BSOD, bugcheck 0x139) on the first model it drew, while the same models
	/// spawn fine from the probes. Every model stays loadable by path, but is developer-only until the cause is found (see docs\TESTING.md).
	/// Categories are switched on for testing with "show:&lt;path prefix&gt;" entries in the debug switch file.
	/// </summary>
	static bool IsSpawnable( string path )
	{
		// Helper volumes (invisible boxes in the game: single chunk on the engine's volume material) are named "..._volume", "volume", "weather_volume/...". "..._no_volume" meshes are real models.
		var name = path[(path.LastIndexOf( '/' ) + 1)..];
		if ( path.Contains( "weather_volume/", StringComparison.OrdinalIgnoreCase ) || ( name.Contains( "volume", StringComparison.OrdinalIgnoreCase ) && !name.Contains( "no_vol", StringComparison.OrdinalIgnoreCase ) ) )
			return false;

		return _switches is { } groups && ( groups.Contains( "meshall" ) || groups.Any( g => g.StartsWith( "show:", StringComparison.OrdinalIgnoreCase ) && path.StartsWith( g[5..], StringComparison.OrdinalIgnoreCase ) ) );
	}

	/// <summary>
	/// Sound lives in content0/soundspc.cache: loose .wem files, plus Wwise soundbanks that embed more of them.
	/// The game has no name table for the audio, so embedded files are grouped by bank (combat, sign_igni, ...)
	/// and named by their numeric id: sounds/{bank}/{id}.wem, and sounds/loose/{id}.wem.
	/// </summary>
	void RegisterSounds( MountContext context )
	{
		_sounds = SoundCache.Open( Path.Combine( Content0Dir, "soundspc.cache" ) );

		using ( var stream = typeof( Witcher3Mount ).Assembly.GetManifestResourceStream( "packed_codebooks_aoTuV_603.bin" ) ?? throw new InvalidOperationException( "Codebook library missing from the mount" ) )
		using ( var memory = new MemoryStream() )
		{
			stream.CopyTo( memory );
			_codebooks = CodebookLibrary.Load( memory.ToArray() );
		}

		// A bank can embed just the first part of a long streamed track (a "prefetch" head) while the whole track sits loose
		// in the cache under the same id. For all 648 such heads the loose file is larger and starts with identical audio,
		// so those bank entries are served from the loose file.
		var looseById = _sounds.Entries
			.Where( e => e.Name.EndsWith( ".wem", StringComparison.OrdinalIgnoreCase ) )
			.ToDictionary( e => Path.GetFileNameWithoutExtension( e.Name ), e => e );

		int loose = 0, embedded = 0, duplicates = 0, redirected = 0;
		foreach ( var entry in _sounds.Entries )
		{
			if ( entry.Name.EndsWith( ".wem", StringComparison.OrdinalIgnoreCase ) )
			{
				context.Add( ResourceType.Sound, $"sounds/loose/{entry.Name}", new WemLoader( entry, 0, (int)entry.Size ) );
				loose++;
			}
			else if ( entry.Name.EndsWith( ".bnk", StringComparison.OrdinalIgnoreCase ) )
			{
				var bank = Path.GetFileNameWithoutExtension( entry.Name );
				var seen = new HashSet<uint>();

				foreach ( var wem in WwiseBank.ReadIndex( _sounds, entry ) )
				{
					if ( !seen.Add( wem.Id ) )
					{
						duplicates++;
						continue;
					}

					if ( looseById.TryGetValue( wem.Id.ToString(), out var full ) && full.Size > wem.Size )
					{
						context.Add( ResourceType.Sound, $"sounds/{bank}/{wem.Id}.wem", new WemLoader( full, 0, (int)full.Size ) );
						redirected++;
					}
					else
					{
						context.Add( ResourceType.Sound, $"sounds/{bank}/{wem.Id}.wem", new WemLoader( entry, wem.Offset, wem.Size ) );
					}

					embedded++;
				}
			}
		}

		Log.Info( $"Registered sounds: {loose} loose, {embedded} embedded in banks ({redirected} served from their full loose copy, {duplicates} repeated ids skipped)" );
	}

	protected override void Shutdown()
	{
		_activeInstance = null;
		_mountElapsedMs = 0;
		Interlocked.Exchange( ref _prewarmActive, 0 );
		ShaderProgress = IdleShaderProgress;
		ShaderPrewarmLoader.Shutdown();

		_shaderBridge?.Dispose();
		_shaderBridge = null;
		_shaders?.Dispose();
		_shaders = null;

		_rigs = null;
		NativeAnimLoader.ClearCaches();
		SpeechLoader.Shutdown();
		AudioEventLoader.Shutdown();
		InteractablesLoader.Shutdown();
		CommunityLoader.Shutdown();
		NavData.Shutdown();
		SwfLoader.Shutdown();
		ParticleLoader.Shutdown();
		FacialLoader.Shutdown();
		AnimEventsLoader.Shutdown();
		SurfaceLoader.Shutdown();
		WeaponLoader.Shutdown();
		_worldFiles = null;
		_terrains.Clear();
		_groundArrays.Clear();
		_arrayBlob = null;
		_arrayBlobEntry = null;
		_codebooks = null;

		_sounds?.Dispose();
		_sounds = null;
		_textures?.Dispose();
		_textures = null;
		lock ( _collisionsLock )
		{
			_collisions?.Dispose();
			_collisions = null;
			_collisionsTried = false;
		}
		_index?.Dispose();
		_index = null;

		IsMounted = false;
	}
}

/// <summary>One Wwise audio file (a loose .wem, or a slice of a soundbank): converted to something the engine can play.</summary>
class WemLoader( SoundCacheEntry entry, int offset, int size ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "snd", Path );
		var wem = Host.Sounds.Read( entry, offset, size );
		return DecodeWem( Path, entry.Name, wem, Host );
	}

	internal static SoundFile DecodeWem( string resourcePath, string debugName, byte[] wem, Witcher3Mount host )
	{
		if ( WwiseVorbis.IsWwiseVorbis( wem ) )
		{
			var ogg = WwiseVorbis.ToOgg( wem, host.Codebooks, out var info );
			return SoundFile.FromOgg( resourcePath, ogg, new SoundFile.LoadOptions { LoopStart = info.LoopStart ?? -1, LoopEnd = info.LoopEnd ?? 0 } );
		}

		// Opus and PTADPCM are decoded here to PCM. Soundbanks hold some Opus files as short "prefetch" heads
		// (the rest streams from a loose .wem); those play what's there.
		WwisePcm? decoded = null;
		if ( WwiseOpus.IsWwiseOpus( wem ) )
			decoded = WwiseOpus.Decode( wem, allowTruncated: true );
		else if ( WwisePtadpcm.IsPtadpcm( wem ) )
			decoded = WwisePtadpcm.Decode( wem, allowTruncated: true );

		if ( decoded is { } pcm )
		{
			var samples = Downmix.ToStereo( pcm.Samples, pcm.Channels );
			var channels = pcm.Channels == 1 ? 1 : 2;

			return SoundFile.FromPcm( resourcePath, System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() ), new SoundFile.PcmOptions
			{
				Channels = channels,
				Rate = (uint)pcm.SampleRate,
				Bits = 16,
				LoopStart = pcm.LoopStart ?? -1,
				LoopEnd = pcm.LoopEnd ?? 0,
			} );
		}

		var tag = wem.Length >= 0x16 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian( wem.AsSpan( 0x14 ) ) : 0;
		throw new NotSupportedException( $"{debugName}: audio codec 0x{tag:X4} isn't supported yet" );
	}
}

/// <summary>Loads one bundle entry as UTF-8 text.</summary>
class BundleTextLoader( BundleEntry entry ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load() => System.Text.Encoding.UTF8.GetString( entry.Bundle.Read( entry ) );
}

/// <summary>An .xbm that carries its own pixels (no texture.cache entry): parse the CR2W and upload the resident mips.</summary>
class InlineXbmLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "xbm", Path );
		var xbm = Xbm.Parse( file.Bundle.Read( file ) );
		if ( !xbm.TryToTextureEntry( file.Name, out var entry, out var reason ) )
			throw new NotSupportedException( $"{file.Name}: {reason}" );

		var pixels = xbm.TightPixels();

		// The engine has no one-channel colour format that DDS can express, so grayscale becomes grey RGBA8.
		if ( entry.FormatByte == TextureLayout.Gray8FormatByte )
		{
			pixels = TextureLayout.ExpandGray8( pixels );
			entry = entry with { FormatByte = TextureLayout.Rgba8FormatByte, UncompressedSize = (uint)pixels.Length };
		}

		return CachedTextureLoader.Build( entry, TextureKind.Texture2D, pixels );
	}
}

/// <summary>Inflates a texture.cache entry and builds the matching engine texture (2D, cube or array).</summary>
class CachedTextureLoader( TextureCacheEntry entry, TextureKind kind ) : ResourceLoader<Witcher3Mount>
{
	static ImageFormat EngineFormat( byte formatByte ) => formatByte switch
	{
		TextureLayout.R16FFormatByte => ImageFormat.R16F,
		TextureLayout.Rgba16FFormatByte => ImageFormat.RGBA16161616F,
		TextureLayout.Rgba32FFormatByte => ImageFormat.RGBA32323232F,
		0x07 => ImageFormat.DXT1,
		0x08 => ImageFormat.DXT5,
		0x0A => ImageFormat.BC7,
		0x0D => ImageFormat.DXT3,
		0x0E => ImageFormat.ATI1N,
		0x0F => ImageFormat.ATI2N,
		_ => ImageFormat.RGBA8888, // RGBA8 (0x00, 0xFD)
	};

	protected override object Load()
	{
		Witcher3Mount.Trace( "tex", Path );
		return Build( entry, kind, Host.Textures.ReadPixels( entry ) );
	}

	/// <summary>
	/// Largest width or height of a 2D texture the mount uploads: the engine's own texture streaming limit for the player's Texture Quality
	/// (r_texture_stream_max_resolution: Low 1024, Medium 2048, High 4096, Ultra unlimited). Measured in the Sandbox gamemode's spawn menu with Texture Quality on Medium:
	/// textures capped at 256, 1024 and 2048 draw fine, 4096 x 4096 BC1 and BC3 ones with any mip chain (2 or 12 levels) hang the GPU (VK_ERROR_DEVICE_LOST, invalid write
	/// at address 0; once a BSOD), and a 4096 texture with a single level works. That fits the streamer dropping mips above its limit from data it did not expect, but it is
	/// an inference. Not measured on the other quality settings. The "maxtex=N" debug switch overrides this.
	/// </summary>
	public static int MaxTextureSize => Witcher3Mount.SwitchValue( "maxtex" ) ?? Witcher3Mount.StreamLimit;

	/// <summary>Drops the top mips of a 2D texture's cache-layout data (mip 0 first) until it is at most <paramref name="max"/> pixels wide and high.</summary>
	public static (TextureCacheEntry Entry, byte[] Pixels) CapSize( TextureCacheEntry entry, byte[] pixels, int max )
	{
		var skip = 0;
		var at = 0;
		int w = entry.Width, h = entry.Height;
		while ( ( w > max || h > max ) && skip < entry.MipCount - 1 )
		{
			at += TextureLayout.MipSize( entry.FormatByte, w, h );
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
			skip++;
		}

		return skip == 0 ? (entry, pixels) : (entry with { Width = (ushort)w, Height = (ushort)h, MipCount = (ushort)(entry.MipCount - skip) }, pixels[at..]);
	}

	/// <summary>Debug (crash bisect): keeps only the first <paramref name="max"/> mips of a 2D texture (the largest ones; cache data is mip 0 first). Null leaves it alone.</summary>
	public static (TextureCacheEntry Entry, byte[] Pixels) LimitMips( TextureCacheEntry entry, byte[] pixels, int? max )
	{
		if ( max is not { } keep || keep >= entry.MipCount || keep < 1 )
			return (entry, pixels);

		var size = 0;
		int w = entry.Width, h = entry.Height;
		for ( var i = 0; i < keep; i++ )
		{
			size += TextureLayout.MipSize( entry.FormatByte, w, h );
			w = Math.Max( 1, w / 2 );
			h = Math.Max( 1, h / 2 );
		}

		return (entry with { MipCount = (ushort)keep }, pixels[..size]);
	}

	/// <summary>Builds the engine texture from cache-layout pixel data.</summary>
	public static Texture Build( TextureCacheEntry entry, TextureKind kind, byte[] pixels )
	{
		if ( kind == TextureKind.Texture2D )
		{
			(entry, pixels) = CapSize( entry, pixels, MaxTextureSize );
			(entry, pixels) = LimitMips( entry, pixels, Witcher3Mount.SwitchValue( "maxmips" ) );
			return TextureLoader.FromDds( Dds.Build( entry, pixels ) );
		}

		var width = entry.Width;
		var height = entry.Height;

		byte[] data;
		if ( kind == TextureKind.Cube )
		{
			// The engine refuses to create a cube map in a compressed format, so BC1-BC5 cubes are decoded to RGBA8 first.
			var cubeEntry = entry;
			if ( TextureLayout.CanDecompress( cubeEntry ) )
				(cubeEntry, pixels) = TextureLayout.Decompress( cubeEntry, pixels, mipMajor: true );

			data = TextureLayout.ToEngineCube( cubeEntry, pixels );

			return Texture.CreateCube( width, height, EngineFormat( cubeEntry.FormatByte ) )
				.WithMips( entry.MipCount )
				.WithData( data )
				.WithStaticUsage()
				.Finish();
		}

		// The installed engine build shrinks an array's slice count with every mip, so arrays go up as mip 0 only.
		data = TextureLayout.ArrayMip0( entry, pixels );

		return Texture.CreateArray( width, height, entry.SliceCount, EngineFormat( entry.FormatByte ) )
			.WithMips( 1 )
			.WithData( data )
			.WithStaticUsage()
			.Finish();
	}
}

/// <summary>
/// One slice of a texture array as a 2D texture with its own mip chain. A mount cannot set the render attributes an array texture needs in a shader, and the engine
/// builds arrays without mips, so shaders that want an array (the terrain's ground textures) take one 2D texture per slice instead. Registered as <c>&lt;array path&gt;.slice&lt;n&gt;</c>.
/// </summary>
class ArraySliceLoader( TextureCacheEntry entry, int slice ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "slice", Path );
		var chain = TextureLayout.ChainSize( entry );
		var all = Host.ArrayPixels( entry );
		if ( all.Length != chain * entry.SliceCount )
			throw new InvalidDataException( $"{entry.Name}: {all.Length} bytes isn't {entry.SliceCount} x {chain}" );

		var (sliceEntry, pixels) = CachedTextureLoader.CapSize( entry with { SliceCount = 1 }, TextureLayout.ArraySlice( entry, all, slice ), CachedTextureLoader.MaxTextureSize );
		return TextureLoader.FromDds( Dds.Build( sliceEntry, pixels ) );
	}
}
