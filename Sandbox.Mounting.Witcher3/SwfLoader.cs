using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts embedded <c>CSwfTexture</c> bitmaps, Scaleform <c>CFX</c> atlas metadata, and full display-list
/// scene graphs from The Witcher 3 <c>.redswf</c> Scaleform archives lazily via <see cref="ResourceLoader.ResolveChild"/> at:
/// <list type="bullet">
///   <item><c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/&lt;indexOrLinkageName&gt;.vtex</c> (<see cref="ResourceType.Texture"/>)</item>
///   <item><c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/atlas.json</c> (<see cref="ResourceType.Text"/>)</item>
///   <item><c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/scene.json</c> (<see cref="ResourceType.Text"/>)</item>
/// </list>
/// Only <c>.redswf</c> files that are actually requested are parsed.
/// </summary>
static class SwfLoader
{
	const string SwfExtension = ".redswf";
	internal const string SwfPrefix = "swf/";
	const string DefaultTestPath = "mount://witcher3/swf/gameplay/gui_new/swf/hud/hud_wolfstatbars/0.vtex";
	static readonly string[] DefaultAtlasTestStems =
	[
		"gameplay/gui_new/swf/hud/hud_wolfstatbars",
		"gameplay/gui_new/swf/hud/hud_minimap2",
	];
	static readonly string[] DefaultSceneTestStems =
	[
		"gameplay/gui_new/swf/hud/hud_wolfstatbars",
		"gameplay/gui_new/swf/hud/hud_minimap2",
		"gameplay/gui_new/swf/hud/hud_quests",
		"gameplay/gui_new/swf/hud/hud_iteminfo",
		"gameplay/gui_new/swf/hud/hud_dialog",
		"gameplay/gui_new/swf/inventory/panel_inventory",
		"gameplay/gui_new/swf/journal/panel_journal_quests",
		"gameplay/gui_new/swf/worldmap/panel_worldmap",
	];

	internal static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static readonly List<SwfResourceLoader> RegisteredLoaders = [];
	static readonly Dictionary<string, SwfResourceLoader> LoadersByStem = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Discovers all <c>.redswf</c> files in <see cref="Witcher3Mount.Index"/> and registers one lazy parent
	/// <see cref="SwfResourceLoader"/> per file at <c>swf/&lt;pathWithoutExt&gt;</c>.
	/// </summary>
	public static void Register( MountContext context, Witcher3Mount mount )
	{
		var index = mount.Index;
		var count = 0;

		lock ( RegistryLock )
		{
			LoadersByStem.Clear();
			foreach ( var (path, entry) in index.Files )
			{
				if ( !path.EndsWith( SwfExtension, StringComparison.OrdinalIgnoreCase ) )
					continue;

				var stem = path[..^SwfExtension.Length];
				var loader = new SwfResourceLoader( entry, path, stem ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.Text, $"{SwfPrefix}{stem}", loader );
				RegisteredLoaders.Add( loader );
				LoadersByStem[stem] = loader;
				count++;
			}
		}

		Log.Info( $"Registered {count} .redswf archives (lazy): mount://witcher3/{SwfPrefix}<path>/<index|linkageName>.vtex, atlas.json, scene.json" );
	}

	/// <summary>Releases all cached parsed SWF texture and atlas tables on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			foreach ( var loader in RegisteredLoaders )
				loader.ClearCache();

			RegisteredLoaders.Clear();
			LoadersByStem.Clear();
		}
	}

	/// <summary>Console command that tests loading a <c>CSwfTexture</c> from a <c>.redswf</c> archive via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_swf_test", Help = "Test loading a Witcher 3 .redswf CSwfTexture via ResolveChild. Usage: witcher3_swf_test [mountPath]" )]
	public static void SwfTestCommand( string? pathArg = null )
	{
		var path = string.IsNullOrWhiteSpace( pathArg ) ? DefaultTestPath : pathArg.Trim();
		Log.Info( $"[witcher3_swf_test] Loading {path} ..." );

		var tex = Texture.Load( path );
		if ( tex is null )
		{
			Log.Warning( $"[witcher3_swf_test] FAILED to load {path}" );
			return;
		}

		Log.Info( $"[witcher3_swf_test] OK: {path} | Width={tex.Width}, Height={tex.Height}, IsLoaded={tex.IsLoaded}" );
	}

	/// <summary>Console command that tests extracting Scaleform <c>CFX</c> sprite bounds and UV sub-rects via <c>atlas.json</c>.</summary>
	[ConCmd( "witcher3_swf_atlas_test", Help = "Test extracting CFX sprite bounds / UV sub-rects (atlas.json) for hud_wolfstatbars and hud_minimap2, or a custom SWF stem." )]
	public static void SwfAtlasTestCommand( string? pathArg = null )
	{
		var stems = string.IsNullOrWhiteSpace( pathArg )
			? DefaultAtlasTestStems
			: [NormalizeStem( pathArg )];

		foreach ( var stem in stems )
		{
			SwfResourceLoader? loader;
			lock ( RegistryLock )
				LoadersByStem.TryGetValue( stem, out loader );

			if ( loader is null )
			{
				Log.Warning( $"[witcher3_swf_atlas_test] No registered .redswf for '{stem}'" );
				continue;
			}

			try
			{
				var atlas = loader.EnsureAtlasParsed();
				var json = loader.BuildAtlasJson();
				var sample = atlas.SubImages.Count > 0
					? $" sampleSubImage[0]=char#{atlas.SubImages[0].CharacterId} tex={atlas.SubImages[0].TextureIndex} px=({atlas.SubImages[0].X1},{atlas.SubImages[0].Y1})-({atlas.SubImages[0].X2},{atlas.SubImages[0].Y2}) uv=({atlas.SubImages[0].U0:F3},{atlas.SubImages[0].V0:F3})-({atlas.SubImages[0].U1:F3},{atlas.SubImages[0].V1:F3})"
					: "";
				Log.Info(
					$"[witcher3_swf_atlas_test] OK: mount://witcher3/{SwfPrefix}{stem}/atlas.json ({json.Length} chars) | " +
					$"CFX v{atlas.Version}, tags={atlas.TotalTags}, textures={atlas.Textures.Count}, extImages={atlas.ExternalImages.Count}, " +
					$"subImages={atlas.SubImages.Count}, shapes={atlas.Shapes.Count}, symbols={atlas.Symbols.Count}{sample}" );
			}
			catch ( Exception ex )
			{
				Log.Warning( $"[witcher3_swf_atlas_test] FAILED '{stem}': {ex.Message}" );
			}
		}
	}

	/// <summary>Console command that tests extracting full Scaleform <c>CFX</c> display-list scene graphs via <c>scene.json</c>.</summary>
	[ConCmd( "witcher3_swf_scene_test", Help = "Test extracting full CFX display-list scene.json for core HUD and panel SWFs, or a custom SWF stem." )]
	public static void SwfSceneTestCommand( string? pathArg = null )
	{
		var stems = string.IsNullOrWhiteSpace( pathArg )
			? DefaultSceneTestStems
			: [NormalizeStem( pathArg )];

		var okCount = 0;
		foreach ( var rawStem in stems )
		{
			var (resolvedStem, loader) = FindLoader( rawStem );
			if ( loader is null )
			{
				Log.Warning( $"[witcher3_swf_scene_test] No registered .redswf for '{rawStem}'" );
				continue;
			}

			try
			{
				var scene = loader.EnsureSceneParsed();
				var json = loader.BuildSceneJson();

				var rootSprite = scene.Sprites.Count > 0 ? scene.Sprites[0] : null;
				var rootNames = rootSprite is null
					? Array.Empty<string>()
					: rootSprite.Frames
						.SelectMany( f => f.Places )
						.Select( p => p.Name )
						.Where( n => !string.IsNullOrEmpty( n ) )
						.Distinct( StringComparer.Ordinal )
						.Take( 8 )
						.ToArray();

				var namesSummary = rootNames.Length > 0
					? $" rootNames=[{string.Join( ", ", rootNames )}]"
					: "";

				Log.Info(
					$"[witcher3_swf_scene_test] OK: mount://witcher3/{SwfPrefix}{resolvedStem}/scene.json ({json.Length} chars) | " +
					$"v{scene.Version} {scene.Stage.Width:0}x{scene.Stage.Height:0}@{scene.Stage.Fps:0.#}fps ({scene.Stage.FrameCount}f), " +
					$"tex={scene.Textures.Count}, subImg={scene.SubImages.Count}, shapes={scene.Shapes.Count}, " +
					$"texts={scene.EditTexts.Count}, sprites={scene.Sprites.Count}{namesSummary}" );
				okCount++;
			}
			catch ( Exception ex )
			{
				Log.Warning( $"[witcher3_swf_scene_test] FAILED '{resolvedStem}': {ex.Message}" );
			}
		}

		Log.Info( $"[witcher3_swf_scene_test] Summary: {okCount}/{stems.Length} passed" );
	}

	static (string Stem, SwfResourceLoader? Loader) FindLoader( string stemOrName )
	{
		lock ( RegistryLock )
		{
			if ( LoadersByStem.TryGetValue( stemOrName, out var exact ) )
				return (stemOrName, exact);

			var suffix = "/" + stemOrName;
			foreach ( var (k, v) in LoadersByStem )
			{
				if ( k.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
					return (k, v);
			}
		}

		return (stemOrName, null);
	}

	static string NormalizeStem( string raw )
	{
		var s = raw.Trim().Replace( '\\', '/' );
		const string mountPrefix = "mount://witcher3/";
		if ( s.StartsWith( mountPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[mountPrefix.Length..];
		if ( s.StartsWith( SwfPrefix, StringComparison.OrdinalIgnoreCase ) )
			s = s[SwfPrefix.Length..];
		if ( s.EndsWith( "/atlas.json", StringComparison.OrdinalIgnoreCase ) )
			s = s[..^"/atlas.json".Length];
		if ( s.EndsWith( "/scene.json", StringComparison.OrdinalIgnoreCase ) )
			s = s[..^"/scene.json".Length];
		if ( s.EndsWith( SwfExtension, StringComparison.OrdinalIgnoreCase ) )
			s = s[..^SwfExtension.Length];
		return s.Trim( '/' );
	}
}

/// <summary>One parsed <c>CSwfTexture</c> chunk extracted from a <c>.redswf</c> CR2W file.</summary>
sealed record SwfTextureEntry(
	int Index,
	string DebugName,
	string LinkageName,
	int Width,
	int Height,
	string Compression,
	string RawFormat,
	IReadOnlyList<XbmMip> Mips,
	byte[] ResidentData );

/// <summary>Texture descriptor emitted in <c>atlas.json</c>.</summary>
sealed record SwfAtlasTextureJson( int Index, string LinkageName, int Width, int Height, string Compression, string VtexPath );

/// <summary>One Scaleform <c>DefineExternalImage</c> (tag 1001) or <c>DefineExternalImage2</c> (tag 1009) entry.</summary>
sealed record SwfExternalImageJson( int ImageId, int Flags, int BitmapFormat, int Width, int Height, string ExportName, string FileName, int TextureIndex );

/// <summary>One Scaleform <c>DefineSubImage</c> (tag 1008) atlas sub-rectangle with pixel bounds and normalized UVs.</summary>
sealed record SwfSubImageJson( int CharacterId, int ImageId, int TextureIndex, string TextureName, int X1, int Y1, int X2, int Y2, float U0, float V0, float U1, float V1 );

/// <summary>One SWF <c>DefineShape</c>/<c>2</c>/<c>3</c>/<c>4</c> (tags 2, 22, 32, 83) character ID and bounding rectangle in pixels.</summary>
sealed record SwfShapeBoundsJson( int CharacterId, int TagCode, float XMin, float YMin, float XMax, float YMax );

/// <summary>One SWF <c>ExportAssets</c> (tag 56) or <c>SymbolClass</c> (tag 76) character ID to symbol name mapping.</summary>
sealed record SwfSymbolJson( int CharacterId, string Name );

/// <summary>Complete parsed Scaleform <c>CFX</c> atlas payload for a <c>.redswf</c> archive.</summary>
sealed record SwfAtlasData(
	string Swf,
	int Version,
	float StageWidth,
	float StageHeight,
	float FrameRate,
	int FrameCount,
	int TotalTags,
	IReadOnlyList<SwfAtlasTextureJson> Textures,
	IReadOnlyList<SwfExternalImageJson> ExternalImages,
	IReadOnlyList<SwfSubImageJson> SubImages,
	IReadOnlyList<SwfShapeBoundsJson> Shapes,
	IReadOnlyList<SwfSymbolJson> Symbols );

/// <summary>Stage dimensions and frame timing emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneStageJson( float Width, float Height, float Fps, int FrameCount );

/// <summary>Texture entry emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneTextureJson( int Idx, string Path, int Width, int Height );

/// <summary>Atlas sub-image UV rectangle emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneSubImageJson( int CharId, int TexIdx, int X1, int Y1, int X2, int Y2, float U0, float V0, float U1, float V1 );

/// <summary>Parsed <c>DefineShape</c>/<c>2</c>/<c>3</c>/<c>4</c> entry with fill bitmap or solid color emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneShapeJson( int CharId, float[] Bounds, int SubImageId, int ExtImageId, int[]? SolidColor );

/// <summary>Parsed <c>DefineEditText</c> (tag 37) text field emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneEditTextJson(
	int CharId,
	float[] Bounds,
	string FontClass,
	float FontSizePx,
	int[] Color,
	string Align,
	bool Multiline,
	bool WordWrap,
	string InitialText );

/// <summary>Parsed <c>PlaceObject</c>/<c>PlaceObject2</c>/<c>PlaceObject3</c> display-list placement emitted in <c>scene.json</c>.</summary>
sealed record SwfScenePlaceJson(
	int Depth,
	int CharId,
	string? Name,
	bool HasMatrix,
	float[]? Matrix,
	bool HasCx,
	float[]? CxMul,
	int[]? CxAdd,
	int ClipDepth,
	bool Visible,
	bool Move );

/// <summary>One timeline frame's placement and removal operations emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneFrameJson( IReadOnlyList<SwfScenePlaceJson> Places, IReadOnlyList<int> Removes );

/// <summary>Root timeline (<c>id = 0</c>) or <c>DefineSprite</c> (tag 39) movie clip emitted in <c>scene.json</c>.</summary>
sealed record SwfSceneSpriteJson(
	int Id,
	string SymbolName,
	int FrameCount,
	Dictionary<string, int> FrameLabels,
	float[]? ScalingGrid,
	IReadOnlyList<SwfSceneFrameJson> Frames );

/// <summary>Complete parsed Scaleform <c>CFX</c> display-list scene graph for a <c>.redswf</c> archive.</summary>
sealed record SwfSceneData(
	string Swf,
	int Version,
	SwfSceneStageJson Stage,
	IReadOnlyList<SwfSceneTextureJson> Textures,
	IReadOnlyList<SwfSceneSubImageJson> SubImages,
	IReadOnlyList<SwfSceneShapeJson> Shapes,
	IReadOnlyList<SwfSceneEditTextJson> EditTexts,
	IReadOnlyList<SwfSceneSpriteJson> Sprites );

/// <summary>
/// Parent loader for one <c>.redswf</c> file registered at <c>mount://witcher3/swf/&lt;pathWithoutExt&gt;</c>.
/// Lazily parses its <c>CSwfTexture</c> chunks and <c>CSwfResource</c> <c>CFX</c> stream on first lookup and resolves:
/// <list type="bullet">
///   <item><c>&lt;index&gt;.vtex</c> or <c>&lt;linkageName&gt;.vtex</c> as <see cref="ResourceType.Texture"/></item>
///   <item><c>atlas.json</c> as <see cref="ResourceType.Text"/></item>
///   <item><c>scene.json</c> as <see cref="ResourceType.Text"/></item>
/// </list>
/// </summary>
sealed class SwfResourceLoader( BundleEntry file, string normalizedPath, string stem ) : ResourceLoader<Witcher3Mount>
{
	const string VtexExtension = ".vtex";
	const string AtlasFileName = "atlas.json";
	const string SceneFileName = "scene.json";

	readonly object _lock = new();
	List<SwfTextureEntry>? _textures;
	Dictionary<string, SwfTextureEntry>? _byLinkage;
	SwfAtlasData? _atlas;
	string? _atlasJson;
	SwfSceneData? _scene;
	string? _sceneJson;

	(List<SwfTextureEntry> Textures, Dictionary<string, SwfTextureEntry> ByLinkage) EnsureParsed()
	{
		lock ( _lock )
		{
			if ( _textures is not null && _byLinkage is not null )
				return (_textures, _byLinkage);

			var raw = file.Bundle.Read( file );
			var cr2w = Cr2wFile.Parse( raw );
			return ParseTexturesFromCr2w( cr2w );
		}
	}

	(List<SwfTextureEntry> Textures, Dictionary<string, SwfTextureEntry> ByLinkage) ParseTexturesFromCr2w( Cr2wFile cr2w )
	{
		if ( _textures is not null && _byLinkage is not null )
			return (_textures, _byLinkage);

		var textures = new List<SwfTextureEntry>();
		var byLinkage = new Dictionary<string, SwfTextureEntry>( StringComparer.OrdinalIgnoreCase );

		foreach ( var chunk in cr2w.Chunks )
		{
			if ( chunk.TypeName != "CSwfTexture" )
				continue;

			var parsed = ParseSwfTextureChunk( cr2w, chunk, textures.Count, normalizedPath );
			textures.Add( parsed );

			if ( !string.IsNullOrWhiteSpace( parsed.LinkageName ) )
			{
				byLinkage.TryAdd( parsed.LinkageName, parsed );

				var linkStem = System.IO.Path.GetFileNameWithoutExtension( parsed.LinkageName );
				if ( !string.IsNullOrWhiteSpace( linkStem ) )
					byLinkage.TryAdd( linkStem, parsed );
			}
		}

		_textures = textures;
		_byLinkage = byLinkage;
		return (textures, byLinkage);
	}

	internal SwfAtlasData EnsureAtlasParsed()
	{
		lock ( _lock )
		{
			if ( _atlas is not null )
				return _atlas;

			var raw = file.Bundle.Read( file );
			var cr2w = Cr2wFile.Parse( raw );
			var (textures, _) = ParseTexturesFromCr2w( cr2w );

			_atlas = ParseCfxAtlas( cr2w, textures, normalizedPath, stem );
			return _atlas;
		}
	}

	internal string BuildAtlasJson()
	{
		lock ( _lock )
		{
			if ( _atlasJson is not null )
				return _atlasJson;

			var atlas = EnsureAtlasParsed();
			_atlasJson = DataSerializers.Json( atlas );
			return _atlasJson;
		}
	}

	internal SwfSceneData EnsureSceneParsed()
	{
		lock ( _lock )
		{
			if ( _scene is not null )
				return _scene;

			var raw = file.Bundle.Read( file );
			var cr2w = Cr2wFile.Parse( raw );
			var (textures, _) = ParseTexturesFromCr2w( cr2w );

			_scene = ParseCfxScene( cr2w, textures, normalizedPath, stem );
			return _scene;
		}
	}

	internal string BuildSceneJson()
	{
		lock ( _lock )
		{
			if ( _sceneJson is not null )
				return _sceneJson;

			var scene = EnsureSceneParsed();
			_sceneJson = DataSerializers.Json( scene );
			return _sceneJson;
		}
	}

	internal void ClearCache()
	{
		lock ( _lock )
		{
			_textures = null;
			_byLinkage = null;
			_atlas = null;
			_atlasJson = null;
			_scene = null;
			_sceneJson = null;
		}
	}

	/// <summary>
	/// Parses a single <c>CSwfTexture</c> chunk. Its binary trailer after the CR2W property terminator matches
	/// <c>CBitmapTexture</c> (<see cref="Xbm.Parse"/>):
	/// <c>u32 0</c> (+0), <c>u32 mipCount</c> (+4), <c>mipCount * (u32 width, u32 height, u32 pitch)</c> (+8),
	/// <c>u32 dataSize</c> (+8 + 12*mipCount), <c>u32 16</c> (+12 + 12*mipCount), followed by <c>dataSize</c> raw pixel bytes.
	/// </summary>
	static SwfTextureEntry ParseSwfTextureChunk( Cr2wFile cr2w, Cr2wChunk chunk, int index, string sourcePath )
	{
		var raw = cr2w.Data;
		var props = Cr2wReader.ReadChunk( cr2w, chunk, out var at );

		var width = props.Get<Cr2wScalar>( "width" ) is { } wScalar ? (int)wScalar.Integer : 0;
		var height = props.Get<Cr2wScalar>( "height" ) is { } hScalar ? (int)hScalar.Integer : 0;
		var compression = props.Get<Cr2wScalar>( "compression" )?.Text ?? "";
		var rawFormat = props.Get<Cr2wScalar>( "format" )?.Text ?? "";
		var linkageName = props.Get<Cr2wScalar>( "linkageName" )?.Text ?? "";

		var end = chunk.DataOffset + chunk.DataSize;
		if ( at + 16 > end )
			throw new InvalidDataException( $"{sourcePath}[{index}]: CSwfTexture trailer truncated ({end - at} bytes)" );

		// Trailer: u32 unknown (0), u32 mipCount, mipCount * (u32 width, u32 height, u32 pitch), u32 dataSize, u32 flags (16), raw pixels.
		at += 4;
		var mipCount = (int)BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at ) );
		at += 4;
		if ( mipCount < 1 || mipCount > 32 || at + mipCount * 12 + 8 > end )
			throw new InvalidDataException( $"{sourcePath}[{index}]: implausible CSwfTexture mip table ({mipCount} mips)" );

		var mips = new List<XbmMip>( mipCount );
		for ( var i = 0; i < mipCount; i++, at += 12 )
		{
			mips.Add( new XbmMip(
				BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at ) ),
				BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at + 4 ) ),
				BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at + 8 ) ) ) );
		}

		var dataSize = (int)BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at ) );
		at += 8; // u32 dataSize + u32 flags (u16 16, u16 0)
		if ( dataSize < 0 || at + dataSize > end )
			throw new InvalidDataException( $"{sourcePath}[{index}]: CSwfTexture dataSize {dataSize} overruns chunk" );

		var pixels = raw.AsSpan( at, dataSize ).ToArray();

		if ( width <= 0 )
			width = (int)mips[0].Width;
		if ( height <= 0 )
			height = (int)mips[0].Height;

		var debugName = string.IsNullOrWhiteSpace( linkageName )
			? $"{sourcePath}#{index}"
			: $"{sourcePath}#{index}({linkageName})";

		return new SwfTextureEntry( index, debugName, linkageName, width, height, compression, rawFormat, mips, pixels );
	}

	/// <summary>
	/// Decompresses the <c>CSwfResource</c> Scaleform <c>CFX</c>/<c>GFX</c> trailer and walks its SWF tag stream to extract
	/// <c>DefineExternalImage</c>/<c>2</c> (tags 1001/1009), <c>DefineSubImage</c> (tag 1008) UV sub-rects,
	/// <c>DefineShape</c>/<c>2</c>/<c>3</c>/<c>4</c> (tags 2/22/32/83) bounding rects, and <c>ExportAssets</c>/<c>SymbolClass</c> (tags 56/76).
	/// </summary>
	static SwfAtlasData ParseCfxAtlas( Cr2wFile cr2w, List<SwfTextureEntry> textures, string sourcePath, string stem )
	{
		var texList = textures
			.Select( t => new SwfAtlasTextureJson(
				t.Index,
				t.LinkageName,
				t.Width,
				t.Height,
				t.Compression,
				$"mount://witcher3/{SwfLoader.SwfPrefix}{stem}/{t.Index}.vtex" ) )
			.ToArray();

		var resourceChunk = cr2w.Chunks.FirstOrDefault( c => c.TypeName == "CSwfResource" );
		if ( resourceChunk is null )
		{
			return new SwfAtlasData( sourcePath, 0, 0f, 0f, 0f, 0, 0, texList,
				Array.Empty<SwfExternalImageJson>(), Array.Empty<SwfSubImageJson>(),
				Array.Empty<SwfShapeBoundsJson>(), Array.Empty<SwfSymbolJson>() );
		}

		var raw = cr2w.Data;
		Cr2wReader.ReadChunk( cr2w, resourceChunk, out var at );
		var end = resourceChunk.DataOffset + resourceChunk.DataSize;
		if ( at + 12 > end )
			throw new InvalidDataException( $"{sourcePath}: CSwfResource trailer truncated ({end - at} bytes)" );

		var cfxLen = (int)BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at ) );
		var magic0 = (char)raw[at + 4];
		var magic1 = (char)raw[at + 5];
		var magic2 = (char)raw[at + 6];
		var version = (int)raw[at + 7];
		var payloadStart = at + 12;
		var payloadLen = Math.Min( Math.Max( 0, cfxLen - 8 ), end - payloadStart );

		byte[] swf;
		if ( (magic0 == 'C' && magic1 == 'F' && magic2 == 'X') || (magic0 == 'C' && magic1 == 'W' && magic2 == 'S') )
		{
			swf = DecompressZlib( raw, payloadStart, payloadLen );
		}
		else if ( (magic0 == 'G' && magic1 == 'F' && magic2 == 'X') || (magic0 == 'F' && magic1 == 'W' && magic2 == 'S') )
		{
			swf = raw.AsSpan( payloadStart, payloadLen ).ToArray();
		}
		else
		{
			throw new InvalidDataException( $"{sourcePath}: unrecognized CSwfResource magic '{magic0}{magic1}{magic2}'" );
		}

		if ( swf.Length < 5 )
			throw new InvalidDataException( $"{sourcePath}: decompressed CFX stream too short ({swf.Length} bytes)" );

		var stageRect = ReadSwfRect( swf, 0 );
		var pos = stageRect.BytesRead;
		float frameRate = 0f;
		int frameCount = 0;
		if ( pos + 4 <= swf.Length )
		{
			frameRate = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos ) ) / 256f;
			frameCount = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos + 2 ) );
			pos += 4;
		}

		var externalImages = new List<SwfExternalImageJson>();
		var extByImageId = new Dictionary<int, SwfExternalImageJson>();
		var rawSubImages = new List<(int CharId, int ImageId, int X1, int Y1, int X2, int Y2)>();
		var shapes = new List<SwfShapeBoundsJson>();
		var symbols = new List<SwfSymbolJson>();
		var totalTags = 0;

		while ( pos + 2 <= swf.Length )
		{
			var hdr = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos ) );
			pos += 2;
			var code = hdr >> 6;
			var len = hdr & 0x3F;
			if ( len == 0x3F )
			{
				if ( pos + 4 > swf.Length )
					break;
				len = (int)BinaryPrimitives.ReadUInt32LittleEndian( swf.AsSpan( pos ) );
				pos += 4;
			}

			if ( len < 0 || pos + len > swf.Length )
				break;

			totalTags++;
			var tagSpan = swf.AsSpan( pos, len );

			switch ( code )
			{
				case 2:  // DefineShape
				case 22: // DefineShape2
				case 32: // DefineShape3
				case 83: // DefineShape4
				{
					if ( len >= 3 )
					{
						var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var bounds = ReadSwfRect( swf, pos + 2 );
						shapes.Add( new SwfShapeBoundsJson(
							charId,
							code,
							bounds.XMin / 20f,
							bounds.YMin / 20f,
							bounds.XMax / 20f,
							bounds.YMax / 20f ) );
					}
					break;
				}
				case 56: // ExportAssets
				case 76: // SymbolClass
				{
					if ( len >= 2 )
					{
						var count = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var p = 2;
						for ( var i = 0; i < count && p + 2 <= len; i++ )
						{
							var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( p ) );
							p += 2;
							var nameStart = p;
							while ( p < len && tagSpan[p] != 0 )
								p++;
							var symName = Encoding.UTF8.GetString( tagSpan.Slice( nameStart, p - nameStart ) );
							if ( p < len )
								p++; // skip null terminator
							symbols.Add( new SwfSymbolJson( charId, symName ) );
						}
					}
					break;
				}
				case 1001: // Scaleform DefineExternalImage
				{
					if ( len >= 9 )
					{
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var bitmapFormat = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) );
						var width = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 4 ) );
						var height = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var fileNameLen = (int)tagSpan[8];
						var fileName = 9 + fileNameLen <= len
							? Encoding.UTF8.GetString( tagSpan.Slice( 9, fileNameLen ) )
							: "";
						var texIndex = MatchTextureIndex( textures, fileName, imageId );
						var ext = new SwfExternalImageJson( imageId, 0, bitmapFormat, width, height, "", fileName, texIndex );
						externalImages.Add( ext );
						extByImageId[imageId] = ext;
					}
					break;
				}
				case 1009: // Scaleform DefineExternalImage2
				{
					if ( len >= 12 )
					{
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var flags = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) );
						var bitmapFormat = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 4 ) );
						var width = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var height = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 8 ) );
						var expLen = (int)tagSpan[10];
						var p = 11;
						var exportName = p + expLen <= len
							? Encoding.UTF8.GetString( tagSpan.Slice( p, expLen ) )
							: "";
						p += expLen;
						var fileName = "";
						if ( p < len )
						{
							var fnLen = (int)tagSpan[p++];
							if ( p + fnLen <= len )
								fileName = Encoding.UTF8.GetString( tagSpan.Slice( p, fnLen ) );
						}

						var texIndex = MatchTextureIndex( textures, fileName, imageId );
						var ext = new SwfExternalImageJson( imageId, flags, bitmapFormat, width, height, exportName, fileName, texIndex );
						externalImages.Add( ext );
						extByImageId[imageId] = ext;
					}
					break;
				}
				case 1008: // Scaleform DefineSubImage
				{
					if ( len >= 12 )
					{
						var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) );
						var x1 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 4 ) );
						var y1 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var x2 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 8 ) );
						var y2 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 10 ) );
						rawSubImages.Add( (charId, imageId, x1, y1, x2, y2) );
					}
					break;
				}
			}

			pos += len;
			if ( code == 0 )
				break;
		}

		var subImages = new List<SwfSubImageJson>( rawSubImages.Count );
		foreach ( var sub in rawSubImages )
		{
			var texIndex = -1;
			var texName = "";
			var atlasW = 0;
			var atlasH = 0;

			if ( extByImageId.TryGetValue( sub.ImageId, out var ext ) )
			{
				texIndex = ext.TextureIndex;
				texName = ext.FileName;
				atlasW = ext.Width;
				atlasH = ext.Height;
			}

			if ( texIndex >= 0 && texIndex < textures.Count )
			{
				var tex = textures[texIndex];
				if ( string.IsNullOrEmpty( texName ) )
					texName = tex.LinkageName;
				if ( atlasW <= 0 )
					atlasW = tex.Width;
				if ( atlasH <= 0 )
					atlasH = tex.Height;
			}

			var invW = atlasW > 0 ? 1f / atlasW : 0f;
			var invH = atlasH > 0 ? 1f / atlasH : 0f;
			subImages.Add( new SwfSubImageJson(
				sub.CharId,
				sub.ImageId,
				texIndex,
				texName,
				sub.X1,
				sub.Y1,
				sub.X2,
				sub.Y2,
				sub.X1 * invW,
				sub.Y1 * invH,
				sub.X2 * invW,
				sub.Y2 * invH ) );
		}

		return new SwfAtlasData(
			sourcePath,
			version,
			(stageRect.XMax - stageRect.XMin) / 20f,
			(stageRect.YMax - stageRect.YMin) / 20f,
			frameRate,
			frameCount,
			totalTags,
			texList,
			externalImages,
			subImages,
			shapes,
			symbols );
	}

	static bool TryDecompressCfxStream( Cr2wFile cr2w, string sourcePath, out int version, out byte[] swf )
	{
		version = 0;
		swf = Array.Empty<byte>();

		var resourceChunk = cr2w.Chunks.FirstOrDefault( c => c.TypeName == "CSwfResource" );
		if ( resourceChunk is null )
			return false;

		var raw = cr2w.Data;
		Cr2wReader.ReadChunk( cr2w, resourceChunk, out var at );
		var end = resourceChunk.DataOffset + resourceChunk.DataSize;
		if ( at + 12 > end )
			throw new InvalidDataException( $"{sourcePath}: CSwfResource trailer truncated ({end - at} bytes)" );

		var cfxLen = (int)BinaryPrimitives.ReadUInt32LittleEndian( raw.AsSpan( at ) );
		var magic0 = (char)raw[at + 4];
		var magic1 = (char)raw[at + 5];
		var magic2 = (char)raw[at + 6];
		version = raw[at + 7];
		var payloadStart = at + 12;
		var payloadLen = Math.Min( Math.Max( 0, cfxLen - 8 ), end - payloadStart );

		if ( (magic0 == 'C' && magic1 == 'F' && magic2 == 'X') || (magic0 == 'C' && magic1 == 'W' && magic2 == 'S') )
		{
			swf = DecompressZlib( raw, payloadStart, payloadLen );
		}
		else if ( (magic0 == 'G' && magic1 == 'F' && magic2 == 'X') || (magic0 == 'F' && magic1 == 'W' && magic2 == 'S') )
		{
			swf = raw.AsSpan( payloadStart, payloadLen ).ToArray();
		}
		else
		{
			throw new InvalidDataException( $"{sourcePath}: unrecognized CSwfResource magic '{magic0}{magic1}{magic2}'" );
		}

		if ( swf.Length < 5 )
			throw new InvalidDataException( $"{sourcePath}: decompressed CFX stream too short ({swf.Length} bytes)" );

		return true;
	}

	/// <summary>
	/// Parses the complete decompressed Scaleform <c>CFX</c> display list into a compact scene graph for <c>scene.json</c>:
	/// stage metadata, textures, sub-images, shapes (with bitmap/solid fills), edit texts, scaling grids, frame labels,
	/// root timeline (<c>id = 0</c>), and all <c>DefineSprite</c> (tag 39) movie clips.
	/// </summary>
	static SwfSceneData ParseCfxScene( Cr2wFile cr2w, List<SwfTextureEntry> textures, string sourcePath, string stem )
	{
		var texList = textures
			.Select( t => new SwfSceneTextureJson(
				t.Index,
				$"mount://witcher3/{SwfLoader.SwfPrefix}{stem}/{t.Index}.vtex",
				t.Width,
				t.Height ) )
			.ToArray();

		if ( !TryDecompressCfxStream( cr2w, sourcePath, out var version, out var swf ) )
		{
			return new SwfSceneData(
				sourcePath,
				0,
				new SwfSceneStageJson( 0f, 0f, 0f, 0 ),
				texList,
				Array.Empty<SwfSceneSubImageJson>(),
				Array.Empty<SwfSceneShapeJson>(),
				Array.Empty<SwfSceneEditTextJson>(),
				Array.Empty<SwfSceneSpriteJson>() );
		}

		var stageRect = ReadSwfRect( swf, 0 );
		var pos = stageRect.BytesRead;
		float frameRate = 0f;
		int frameCount = 0;
		if ( pos + 4 <= swf.Length )
		{
			frameRate = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos ) ) / 256f;
			frameCount = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos + 2 ) );
			pos += 4;
		}

		var extByImageId = new Dictionary<int, (int TexIdx, int Width, int Height)>();
		var rawSubImages = new List<(int CharId, int ImageId, int X1, int Y1, int X2, int Y2)>();
		var rawShapes = new List<(int CharId, float[] Bounds, int BitmapId, int[]? SolidColor)>();
		var rawEditTexts = new List<(int CharId, float[] Bounds, int FontId, string FontClass, float FontSizePx, int[] Color, string Align, bool Multiline, bool WordWrap, string InitialText)>();
		var rawSprites = new List<(int Id, int FrameCount, Dictionary<string, int> FrameLabels, List<SwfSceneFrameJson> Frames)>();
		var symbolsById = new Dictionary<int, string>();
		var scalingGridsById = new Dictionary<int, float[]>();
		var fontNamesById = new Dictionary<int, string>();

		// Root timeline (id = 0) accumulates top-level display-list tags.
		var rootLabels = new Dictionary<string, int>( StringComparer.Ordinal );
		var rootFrames = new List<SwfSceneFrameJson>();
		var rootPlaces = new List<SwfScenePlaceJson>();
		var rootRemoves = new List<int>();

		while ( pos + 2 <= swf.Length )
		{
			var hdr = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos ) );
			pos += 2;
			var code = hdr >> 6;
			var len = hdr & 0x3F;
			if ( len == 0x3F )
			{
				if ( pos + 4 > swf.Length )
					break;
				len = (int)BinaryPrimitives.ReadUInt32LittleEndian( swf.AsSpan( pos ) );
				pos += 4;
			}

			if ( len < 0 || pos + len > swf.Length )
				break;

			var tagStart = pos;
			var tagEnd = pos + len;
			var tagSpan = swf.AsSpan( tagStart, len );

			switch ( code )
			{
				case 1: // ShowFrame
					rootFrames.Add( new SwfSceneFrameJson( rootPlaces.ToArray(), rootRemoves.ToArray() ) );
					rootPlaces.Clear();
					rootRemoves.Clear();
					break;

				case 4: // PlaceObject
					if ( TryParsePlaceObject( swf, tagStart, tagEnd, out var p1 ) )
						rootPlaces.Add( p1 );
					break;

				case 5: // RemoveObject
					if ( len >= 4 )
						rootRemoves.Add( BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) ) );
					break;

				case 26: // PlaceObject2
					if ( TryParsePlaceObject2Or3( swf, tagStart, tagEnd, isV3: false, out var p2 ) )
						rootPlaces.Add( p2 );
					break;

				case 28: // RemoveObject2
					if ( len >= 2 )
						rootRemoves.Add( BinaryPrimitives.ReadUInt16LittleEndian( tagSpan ) );
					break;

				case 43: // FrameLabel
					if ( len >= 1 )
					{
						var p = tagStart;
						var label = ReadNullTerminatedUtf8( swf, ref p, tagEnd );
						if ( !string.IsNullOrEmpty( label ) )
							rootLabels[label] = rootFrames.Count;
					}
					break;

				case 70: // PlaceObject3
					if ( TryParsePlaceObject2Or3( swf, tagStart, tagEnd, isV3: true, out var p3 ) )
						rootPlaces.Add( p3 );
					break;

				case 2:  // DefineShape
				case 22: // DefineShape2
				case 32: // DefineShape3
				case 83: // DefineShape4
					if ( TryParseShape( swf, tagStart, tagEnd, code, out var shape ) )
						rawShapes.Add( shape );
					break;

				case 37: // DefineEditText
					if ( TryParseEditText( swf, tagStart, tagEnd, out var editText ) )
						rawEditTexts.Add( editText );
					break;

				case 39: // DefineSprite
					if ( len >= 4 )
					{
						var spriteId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var spriteFrameCount = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) );
						var (spriteLabels, spriteFrames) = ParseTimelineTags( swf, tagStart + 4, tagEnd );
						rawSprites.Add( (spriteId, spriteFrameCount, spriteLabels, spriteFrames) );
					}
					break;

				case 48: // DefineFont2
				case 75: // DefineFont3
					if ( len >= 5 )
					{
						var fontId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var nameLen = (int)tagSpan[4];
						if ( 5 + nameLen <= len )
						{
							var fontName = Encoding.UTF8.GetString( tagSpan.Slice( 5, nameLen ) ).TrimEnd( '\0' );
							if ( !string.IsNullOrEmpty( fontName ) )
								fontNamesById[fontId] = fontName;
						}
					}
					break;

				case 56: // ExportAssets
				case 76: // SymbolClass
					if ( len >= 2 )
					{
						var count = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var p = tagStart + 2;
						for ( var i = 0; i < count && p + 2 <= tagEnd; i++ )
						{
							var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
							p += 2;
							var symName = ReadNullTerminatedUtf8( swf, ref p, tagEnd );
							if ( !string.IsNullOrEmpty( symName ) )
								symbolsById.TryAdd( charId, symName );
						}
					}
					break;

				case 78: // DefineScalingGrid
					if ( len >= 3 )
					{
						var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var rect = ReadSwfRect( swf, tagStart + 2 );
						scalingGridsById[charId] = [rect.XMin / 20f, rect.YMin / 20f, rect.XMax / 20f, rect.YMax / 20f];
					}
					break;

				case 1001: // Scaleform DefineExternalImage
					if ( len >= 9 )
					{
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var width = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 4 ) );
						var height = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var fileNameLen = (int)tagSpan[8];
						var fileName = 9 + fileNameLen <= len
							? Encoding.UTF8.GetString( tagSpan.Slice( 9, fileNameLen ) )
							: "";
						var texIndex = MatchTextureIndex( textures, fileName, imageId );
						extByImageId[imageId] = (texIndex, width, height);
					}
					break;

				case 1009: // Scaleform DefineExternalImage2
					if ( len >= 12 )
					{
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var width = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var height = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 8 ) );
						var expLen = (int)tagSpan[10];
						var p = 11 + expLen;
						var fileName = "";
						if ( p < len )
						{
							var fnLen = (int)tagSpan[p++];
							if ( p + fnLen <= len )
								fileName = Encoding.UTF8.GetString( tagSpan.Slice( p, fnLen ) );
						}

						var texIndex = MatchTextureIndex( textures, fileName, imageId );
						extByImageId[imageId] = (texIndex, width, height);
					}
					break;

				case 1008: // Scaleform DefineSubImage
					if ( len >= 12 )
					{
						var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan );
						var imageId = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 2 ) );
						var x1 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 4 ) );
						var y1 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 6 ) );
						var x2 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 8 ) );
						var y2 = (int)BinaryPrimitives.ReadUInt16LittleEndian( tagSpan.Slice( 10 ) );
						rawSubImages.Add( (charId, imageId, x1, y1, x2, y2) );
					}
					break;
			}

			pos = tagEnd;
			if ( code == 0 )
				break;
		}

		if ( rootFrames.Count == 0 && (rootPlaces.Count > 0 || rootRemoves.Count > 0) )
			rootFrames.Add( new SwfSceneFrameJson( rootPlaces.ToArray(), rootRemoves.ToArray() ) );

		// Build subImages with normalized UVs.
		var subImageIds = new HashSet<int>();
		var subImages = new List<SwfSceneSubImageJson>( rawSubImages.Count );
		foreach ( var sub in rawSubImages )
		{
			subImageIds.Add( sub.CharId );
			var texIndex = -1;
			var atlasW = 0;
			var atlasH = 0;

			if ( extByImageId.TryGetValue( sub.ImageId, out var ext ) )
			{
				texIndex = ext.TexIdx;
				atlasW = ext.Width;
				atlasH = ext.Height;
			}

			if ( texIndex >= 0 && texIndex < textures.Count )
			{
				var tex = textures[texIndex];
				if ( atlasW <= 0 ) atlasW = tex.Width;
				if ( atlasH <= 0 ) atlasH = tex.Height;
			}

			var invW = atlasW > 0 ? 1f / atlasW : 0f;
			var invH = atlasH > 0 ? 1f / atlasH : 0f;
			subImages.Add( new SwfSceneSubImageJson(
				sub.CharId,
				texIndex,
				sub.X1,
				sub.Y1,
				sub.X2,
				sub.Y2,
				sub.X1 * invW,
				sub.Y1 * invH,
				sub.X2 * invW,
				sub.Y2 * invH ) );
		}

		// Resolve shapes against subImages / externalImages / solidColor.
		var shapes = new List<SwfSceneShapeJson>( rawShapes.Count );
		foreach ( var s in rawShapes )
		{
			var subId = 0;
			var extId = 0;
			if ( s.BitmapId > 0 )
			{
				if ( subImageIds.Contains( s.BitmapId ) )
					subId = s.BitmapId;
				else if ( extByImageId.ContainsKey( s.BitmapId ) )
					extId = s.BitmapId;
				else
					extId = s.BitmapId;
			}

			var solid = (subId == 0 && extId == 0) ? s.SolidColor : null;
			shapes.Add( new SwfSceneShapeJson( s.CharId, s.Bounds, subId, extId, solid ) );
		}

		// Resolve editTexts with optional font name fallback.
		var editTexts = new List<SwfSceneEditTextJson>( rawEditTexts.Count );
		foreach ( var et in rawEditTexts )
		{
			var fontClass = et.FontClass;
			if ( string.IsNullOrEmpty( fontClass ) && et.FontId > 0 && fontNamesById.TryGetValue( et.FontId, out var fn ) )
				fontClass = fn;

			editTexts.Add( new SwfSceneEditTextJson(
				et.CharId,
				et.Bounds,
				fontClass,
				et.FontSizePx,
				et.Color,
				et.Align,
				et.Multiline,
				et.WordWrap,
				et.InitialText ) );
		}

		// Build sprites list: root timeline (id = 0) first, followed by all DefineSprite entries.
		var sprites = new List<SwfSceneSpriteJson>( 1 + rawSprites.Count );
		scalingGridsById.TryGetValue( 0, out var rootGrid );
		sprites.Add( new SwfSceneSpriteJson(
			0,
			symbolsById.GetValueOrDefault( 0 ) ?? "",
			Math.Max( frameCount, rootFrames.Count ),
			rootLabels,
			rootGrid,
			rootFrames ) );

		foreach ( var sp in rawSprites )
		{
			scalingGridsById.TryGetValue( sp.Id, out var grid );
			sprites.Add( new SwfSceneSpriteJson(
				sp.Id,
				symbolsById.GetValueOrDefault( sp.Id ) ?? "",
				Math.Max( sp.FrameCount, sp.Frames.Count ),
				sp.FrameLabels,
				grid,
				sp.Frames ) );
		}

		return new SwfSceneData(
			sourcePath,
			version,
			new SwfSceneStageJson(
				(stageRect.XMax - stageRect.XMin) / 20f,
				(stageRect.YMax - stageRect.YMin) / 20f,
				frameRate,
				frameCount ),
			texList,
			subImages,
			shapes,
			editTexts,
			sprites );
	}

	static (Dictionary<string, int> Labels, List<SwfSceneFrameJson> Frames) ParseTimelineTags( byte[] swf, int start, int end )
	{
		var labels = new Dictionary<string, int>( StringComparer.Ordinal );
		var frames = new List<SwfSceneFrameJson>();
		var places = new List<SwfScenePlaceJson>();
		var removes = new List<int>();

		var pos = start;
		while ( pos + 2 <= end )
		{
			var hdr = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( pos ) );
			pos += 2;
			var code = hdr >> 6;
			var len = hdr & 0x3F;
			if ( len == 0x3F )
			{
				if ( pos + 4 > end )
					break;
				len = (int)BinaryPrimitives.ReadUInt32LittleEndian( swf.AsSpan( pos ) );
				pos += 4;
			}

			if ( len < 0 || pos + len > end )
				break;

			var tagStart = pos;
			var tagEnd = pos + len;

			switch ( code )
			{
				case 1: // ShowFrame
					frames.Add( new SwfSceneFrameJson( places.ToArray(), removes.ToArray() ) );
					places.Clear();
					removes.Clear();
					break;

				case 4: // PlaceObject
					if ( TryParsePlaceObject( swf, tagStart, tagEnd, out var p1 ) )
						places.Add( p1 );
					break;

				case 5: // RemoveObject
					if ( len >= 4 )
						removes.Add( BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( tagStart + 2 ) ) );
					break;

				case 26: // PlaceObject2
					if ( TryParsePlaceObject2Or3( swf, tagStart, tagEnd, isV3: false, out var p2 ) )
						places.Add( p2 );
					break;

				case 28: // RemoveObject2
					if ( len >= 2 )
						removes.Add( BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( tagStart ) ) );
					break;

				case 43: // FrameLabel
					if ( len >= 1 )
					{
						var p = tagStart;
						var label = ReadNullTerminatedUtf8( swf, ref p, tagEnd );
						if ( !string.IsNullOrEmpty( label ) )
							labels[label] = frames.Count;
					}
					break;

				case 70: // PlaceObject3
					if ( TryParsePlaceObject2Or3( swf, tagStart, tagEnd, isV3: true, out var p3 ) )
						places.Add( p3 );
					break;
			}

			pos = tagEnd;
			if ( code == 0 )
				break;
		}

		if ( frames.Count == 0 && (places.Count > 0 || removes.Count > 0) )
			frames.Add( new SwfSceneFrameJson( places.ToArray(), removes.ToArray() ) );

		return (labels, frames);
	}

	static bool TryParseShape( byte[] swf, int start, int end, int tagCode, out (int CharId, float[] Bounds, int BitmapId, int[]? SolidColor) result )
	{
		result = default;
		if ( end - start < 3 )
			return false;

		var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( start ) );
		var p = start + 2;
		var bounds = ReadSwfRect( swf, p );
		p += bounds.BytesRead;
		var boundsPx = new float[] { bounds.XMin / 20f, bounds.YMin / 20f, bounds.XMax / 20f, bounds.YMax / 20f };

		// DefineShape4 (tag 83) adds EdgeBounds RECT + 1 flags byte before SHAPEWITHSTYLE.
		if ( tagCode == 83 )
		{
			if ( p >= end )
			{
				result = (charId, boundsPx, 0, null);
				return true;
			}
			var edgeBounds = ReadSwfRect( swf, p );
			p += edgeBounds.BytesRead + 1;
		}

		var hasAlpha = tagCode == 32 || tagCode == 83;
		var allowExtendedCount = tagCode != 2;
		var bitmapId = 0;
		int[]? solidColor = null;

		if ( p < end )
		{
			var fillCount = (int)swf[p++];
			if ( fillCount == 0xFF && allowExtendedCount && p + 2 <= end )
			{
				fillCount = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
				p += 2;
			}

			for ( var i = 0; i < fillCount && p < end; i++ )
			{
				var fillType = swf[p++];
				switch ( fillType )
				{
					case 0x00: // Solid fill
					{
						var colorBytes = hasAlpha ? 4 : 3;
						if ( p + colorBytes > end )
						{
							p = end;
							break;
						}
						solidColor ??= [swf[p], swf[p + 1], swf[p + 2], hasAlpha ? swf[p + 3] : 255];
						p += colorBytes;
						break;
					}
					case 0x10: // Linear gradient
					case 0x12: // Radial gradient
					case 0x13: // Focal radial gradient
					{
						var (_, matBytes) = ReadSwfMatrix( swf, p );
						p += matBytes;
						if ( p >= end )
							break;
						var numGradients = swf[p++] & 0x0F;
						var recBytes = 1 + (hasAlpha ? 4 : 3);
						p += numGradients * recBytes;
						if ( fillType == 0x13 )
							p += 2; // FocalPoint FIXED8
						break;
					}
					case 0x40: // Repeating bitmap
					case 0x41: // Clipped bitmap
					case 0x42: // Non-smoothed repeating bitmap
					case 0x43: // Non-smoothed clipped bitmap
					{
						if ( p + 2 > end )
						{
							p = end;
							break;
						}
						var bmpId = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
						p += 2;
						if ( bmpId != 0xFFFF && bmpId != 0 && bitmapId == 0 )
							bitmapId = bmpId;

						if ( p < end )
						{
							var (_, matBytes) = ReadSwfMatrix( swf, p );
							p += matBytes;
						}
						break;
					}
					default:
						// Unknown fill style type; stop scanning to avoid stream desync.
						p = end;
						break;
				}
			}
		}

		result = (charId, boundsPx, bitmapId, solidColor);
		return true;
	}

	static bool TryParseEditText(
		byte[] swf,
		int start,
		int end,
		out (int CharId, float[] Bounds, int FontId, string FontClass, float FontSizePx, int[] Color, string Align, bool Multiline, bool WordWrap, string InitialText) result )
	{
		result = default;
		if ( end - start < 5 )
			return false;

		var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( start ) );
		var p = start + 2;
		var bounds = ReadSwfRect( swf, p );
		p += bounds.BytesRead;
		if ( p + 2 > end )
			return false;

		var flags0 = swf[p++];
		var flags1 = swf[p++];

		var hasText = (flags0 & 0x80) != 0;
		var wordWrap = (flags0 & 0x40) != 0;
		var multiline = (flags0 & 0x20) != 0;
		var hasTextColor = (flags0 & 0x04) != 0;
		var hasMaxLength = (flags0 & 0x02) != 0;
		var hasFont = (flags0 & 0x01) != 0;

		var hasFontClass = (flags1 & 0x80) != 0;
		var hasLayout = (flags1 & 0x20) != 0;

		var fontId = 0;
		var fontClass = "";
		var fontSizePx = 0f;

		if ( hasFont && p + 2 <= end )
		{
			fontId = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
			p += 2;
		}

		if ( hasFontClass && p < end )
			fontClass = ReadNullTerminatedUtf8( swf, ref p, end );

		if ( (hasFont || hasFontClass) && p + 2 <= end )
		{
			fontSizePx = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) ) / 20f;
			p += 2;
		}

		var color = new int[] { 255, 255, 255, 255 };
		if ( hasTextColor && p + 4 <= end )
		{
			color = [swf[p], swf[p + 1], swf[p + 2], swf[p + 3]];
			p += 4;
		}

		if ( hasMaxLength && p + 2 <= end )
			p += 2;

		var align = "left";
		if ( hasLayout && p + 9 <= end )
		{
			align = swf[p] switch
			{
				0 => "left",
				1 => "right",
				2 => "center",
				3 => "justify",
				_ => "left",
			};
			p += 9; // Align(1) + LeftMargin(2) + RightMargin(2) + Indent(2) + Leading(2)
		}

		// VariableName (null-terminated)
		if ( p < end )
			_ = ReadNullTerminatedUtf8( swf, ref p, end );

		var initialText = "";
		if ( hasText && p < end )
			initialText = ReadNullTerminatedUtf8( swf, ref p, end );

		var boundsPx = new float[] { bounds.XMin / 20f, bounds.YMin / 20f, bounds.XMax / 20f, bounds.YMax / 20f };
		result = (charId, boundsPx, fontId, fontClass, fontSizePx, color, align, multiline, wordWrap, initialText);
		return true;
	}

	static bool TryParsePlaceObject( byte[] swf, int start, int end, out SwfScenePlaceJson place )
	{
		place = default!;
		if ( end - start < 4 )
			return false;

		var p = start;
		var charId = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
		var depth = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p + 2 ) );
		p += 4;

		float[]? matrix = null;
		var hasMatrix = false;
		if ( p < end )
		{
			var (mat, matBytes) = ReadSwfMatrix( swf, p );
			matrix = mat;
			hasMatrix = true;
			p += matBytes;
		}

		float[]? cxMul = null;
		int[]? cxAdd = null;
		var hasCx = false;
		if ( p < end )
		{
			var (mul, add, _) = ReadSwfCxForm( swf, p, withAlpha: false );
			cxMul = mul;
			cxAdd = add;
			hasCx = true;
		}

		place = new SwfScenePlaceJson( depth, charId, null, hasMatrix, matrix, hasCx, cxMul, cxAdd, 0, true, false );
		return true;
	}

	static bool TryParsePlaceObject2Or3( byte[] swf, int start, int end, bool isV3, out SwfScenePlaceJson place )
	{
		place = default!;
		var minLen = isV3 ? 4 : 3;
		if ( end - start < minLen )
			return false;

		var p = start;
		var flags1 = swf[p++];
		var flags2 = isV3 ? swf[p++] : (byte)0;

		var move = (flags1 & 0x01) != 0;
		var hasCharacter = (flags1 & 0x02) != 0;
		var hasMatrix = (flags1 & 0x04) != 0;
		var hasColorTransform = (flags1 & 0x08) != 0;
		var hasRatio = (flags1 & 0x10) != 0;
		var hasName = (flags1 & 0x20) != 0;
		var hasClipDepth = (flags1 & 0x40) != 0;

		var hasFilterList = isV3 && (flags2 & 0x01) != 0;
		var hasBlendMode = isV3 && (flags2 & 0x02) != 0;
		var hasCacheAsBitmap = isV3 && (flags2 & 0x04) != 0;
		var hasClassName = isV3 && (flags2 & 0x08) != 0;
		var hasImage = isV3 && (flags2 & 0x10) != 0;
		var hasVisible = isV3 && (flags2 & 0x20) != 0;

		var depth = (int)BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
		p += 2;

		if ( (hasClassName || (hasImage && hasCharacter)) && p < end )
			_ = ReadNullTerminatedUtf8( swf, ref p, end );

		var charId = 0;
		if ( hasCharacter && p + 2 <= end )
		{
			charId = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
			p += 2;
		}

		float[]? matrix = null;
		if ( hasMatrix && p < end )
		{
			var (mat, matBytes) = ReadSwfMatrix( swf, p );
			matrix = mat;
			p += matBytes;
		}

		float[]? cxMul = null;
		int[]? cxAdd = null;
		if ( hasColorTransform && p < end )
		{
			var (mul, add, cxBytes) = ReadSwfCxForm( swf, p, withAlpha: true );
			cxMul = mul;
			cxAdd = add;
			p += cxBytes;
		}

		if ( hasRatio && p + 2 <= end )
			p += 2;

		string? name = null;
		if ( hasName && p < end )
		{
			var parsedName = ReadNullTerminatedUtf8( swf, ref p, end );
			if ( !string.IsNullOrEmpty( parsedName ) )
				name = parsedName;
		}

		var clipDepth = 0;
		if ( hasClipDepth && p + 2 <= end )
		{
			clipDepth = BinaryPrimitives.ReadUInt16LittleEndian( swf.AsSpan( p ) );
			p += 2;
		}

		if ( hasFilterList && p < end )
			SkipFilterList( swf, ref p, end );

		if ( hasBlendMode && p < end )
			p++;

		if ( hasCacheAsBitmap && p < end )
			p++;

		var visible = true;
		if ( hasVisible && p < end )
			visible = swf[p++] != 0;

		place = new SwfScenePlaceJson( depth, charId, name, hasMatrix, matrix, hasColorTransform, cxMul, cxAdd, clipDepth, visible, move );
		return true;
	}

	static void SkipFilterList( byte[] swf, ref int p, int end )
	{
		if ( p >= end )
			return;
		var count = (int)swf[p++];
		for ( var i = 0; i < count && p < end; i++ )
		{
			var filterId = swf[p++];
			switch ( filterId )
			{
				case 0: // DropShadowFilter
					p += 23;
					break;
				case 1: // BlurFilter
					p += 9;
					break;
				case 2: // GlowFilter
					p += 15;
					break;
				case 3: // BevelFilter
					p += 27;
					break;
				case 4: // GradientGlowFilter
				case 7: // GradientBevelFilter
					if ( p >= end ) return;
					var numColors = (int)swf[p++];
					p += numColors * 5 + 19;
					break;
				case 5: // ConvolutionFilter
					if ( p + 2 > end ) { p = end; return; }
					var mx = (int)swf[p++];
					var my = (int)swf[p++];
					p += 8 + mx * my * 4 + 5;
					break;
				case 6: // ColorMatrixFilter
					p += 80;
					break;
				default:
					p = end;
					return;
			}
		}
	}

	static string ReadNullTerminatedUtf8( byte[] buf, ref int p, int end )
	{
		var start = p;
		while ( p < end && buf[p] != 0 )
			p++;
		var str = Encoding.UTF8.GetString( buf, start, p - start );
		if ( p < end )
			p++; // consume null terminator
		return str;
	}

	static (float[] Matrix, int BytesRead) ReadSwfMatrix( byte[] buf, int offset )
	{
		var bitPos = offset * 8;
		var a = 1f;
		var b = 0f;
		var c = 0f;
		var d = 1f;

		if ( ReadBits( buf, ref bitPos, 1 ) != 0 )
		{
			var nScaleBits = ReadBits( buf, ref bitPos, 5 );
			a = ReadSBits( buf, ref bitPos, nScaleBits ) / 65536f;
			d = ReadSBits( buf, ref bitPos, nScaleBits ) / 65536f;
		}

		if ( ReadBits( buf, ref bitPos, 1 ) != 0 )
		{
			var nRotateBits = ReadBits( buf, ref bitPos, 5 );
			b = ReadSBits( buf, ref bitPos, nRotateBits ) / 65536f;
			c = ReadSBits( buf, ref bitPos, nRotateBits ) / 65536f;
		}

		var nTransBits = ReadBits( buf, ref bitPos, 5 );
		var tx = ReadSBits( buf, ref bitPos, nTransBits ) / 20f;
		var ty = ReadSBits( buf, ref bitPos, nTransBits ) / 20f;

		var endByte = (bitPos + 7) >> 3;
		return ([a, b, c, d, tx, ty], endByte - offset);
	}

	static (float[] Mul, int[] Add, int BytesRead) ReadSwfCxForm( byte[] buf, int offset, bool withAlpha )
	{
		var bitPos = offset * 8;
		var hasAdd = ReadBits( buf, ref bitPos, 1 ) != 0;
		var hasMult = ReadBits( buf, ref bitPos, 1 ) != 0;
		var nbits = ReadBits( buf, ref bitPos, 4 );

		var mul = new float[] { 1f, 1f, 1f, 1f };
		var add = new int[] { 0, 0, 0, 0 };

		if ( hasMult )
		{
			mul[0] = ReadSBits( buf, ref bitPos, nbits ) / 256f;
			mul[1] = ReadSBits( buf, ref bitPos, nbits ) / 256f;
			mul[2] = ReadSBits( buf, ref bitPos, nbits ) / 256f;
			if ( withAlpha )
				mul[3] = ReadSBits( buf, ref bitPos, nbits ) / 256f;
		}

		if ( hasAdd )
		{
			add[0] = ReadSBits( buf, ref bitPos, nbits );
			add[1] = ReadSBits( buf, ref bitPos, nbits );
			add[2] = ReadSBits( buf, ref bitPos, nbits );
			if ( withAlpha )
				add[3] = ReadSBits( buf, ref bitPos, nbits );
		}

		var endByte = (bitPos + 7) >> 3;
		return (mul, add, endByte - offset);
	}

	static byte[] DecompressZlib( byte[] raw, int offset, int length )
	{
		try
		{
			using var input = new MemoryStream( raw, offset, length, writable: false );
			using var zlib = new ZLibStream( input, CompressionMode.Decompress );
			using var output = new MemoryStream();
			zlib.CopyTo( output );
			return output.ToArray();
		}
		catch ( InvalidDataException ) when ( length > 2 )
		{
			// Fallback to raw Deflate skipping the 2-byte zlib header if Adler32 trailer is absent.
			using var input = new MemoryStream( raw, offset + 2, length - 2, writable: false );
			using var deflate = new DeflateStream( input, CompressionMode.Decompress );
			using var output = new MemoryStream();
			deflate.CopyTo( output );
			return output.ToArray();
		}
	}

	static int MatchTextureIndex( List<SwfTextureEntry> textures, string fileName, int fallbackImageId )
	{
		if ( !string.IsNullOrWhiteSpace( fileName ) )
		{
			for ( var i = 0; i < textures.Count; i++ )
			{
				if ( string.Equals( textures[i].LinkageName, fileName, StringComparison.OrdinalIgnoreCase ) )
					return i;
			}

			var stemName = System.IO.Path.GetFileNameWithoutExtension( fileName );
			for ( var i = 0; i < textures.Count; i++ )
			{
				if ( string.Equals( System.IO.Path.GetFileNameWithoutExtension( textures[i].LinkageName ), stemName, StringComparison.OrdinalIgnoreCase ) )
					return i;
			}
		}

		return fallbackImageId >= 0 && fallbackImageId < textures.Count ? fallbackImageId : -1;
	}

	static (int XMin, int XMax, int YMin, int YMax, int BytesRead) ReadSwfRect( byte[] buf, int offset )
	{
		var bitPos = offset * 8;
		var nbits = ReadBits( buf, ref bitPos, 5 );
		var xmin = ReadSBits( buf, ref bitPos, nbits );
		var xmax = ReadSBits( buf, ref bitPos, nbits );
		var ymin = ReadSBits( buf, ref bitPos, nbits );
		var ymax = ReadSBits( buf, ref bitPos, nbits );
		var endByte = (bitPos + 7) >> 3;
		return (xmin, xmax, ymin, ymax, endByte - offset);
	}

	static int ReadBits( byte[] buf, ref int bitPos, int count )
	{
		var val = 0;
		for ( var i = 0; i < count; i++ )
		{
			var byteIdx = bitPos >> 3;
			if ( byteIdx >= buf.Length )
				break;
			var bitIdx = 7 - (bitPos & 7);
			val = (val << 1) | ((buf[byteIdx] >> bitIdx) & 1);
			bitPos++;
		}
		return val;
	}

	static int ReadSBits( byte[] buf, ref int bitPos, int count )
	{
		var val = ReadBits( buf, ref bitPos, count );
		if ( count > 0 && (val & (1 << (count - 1))) != 0 )
			val |= -1 << count;
		return val;
	}

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Texture;

		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) )
			return null;

		if ( name.Equals( AtlasFileName, StringComparison.OrdinalIgnoreCase ) )
		{
			type = ResourceType.Text;
			return new SwfAtlasChildLoader( this );
		}

		if ( name.Equals( SceneFileName, StringComparison.OrdinalIgnoreCase ) )
		{
			type = ResourceType.Text;
			return new SwfSceneChildLoader( this );
		}

		var key = name.EndsWith( VtexExtension, StringComparison.OrdinalIgnoreCase )
			? name[..^VtexExtension.Length]
			: name;

		if ( string.IsNullOrWhiteSpace( key ) )
			return null;

		try
		{
			var (textures, byLinkage) = EnsureParsed();

			if ( int.TryParse( key, NumberStyles.None, CultureInfo.InvariantCulture, out var index ) && index >= 0 && index < textures.Count )
				return new SwfTextureChildLoader( textures[index] );

			if ( byLinkage.TryGetValue( key, out var entry ) )
				return new SwfTextureChildLoader( entry );

			return null;
		}
		catch ( Exception ex )
		{
			SwfLoader.Log.Warning( $"witcher3: failed to resolve swf texture '{name}' in '{normalizedPath}': {ex.Message}" );
			return null;
		}
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "swf", Path );
		var (textures, _) = EnsureParsed();
		var lines = textures.Select( t => $"[{t.Index}] {t.Width}x{t.Height} {t.Compression} {t.LinkageName}".TrimEnd() );
		return $"{normalizedPath}: {textures.Count} CSwfTexture(s)\n" + string.Join( "\n", lines );
	}

	protected override void Shutdown() => ClearCache();
}

/// <summary>Returns the Scaleform <c>CFX</c> atlas JSON for a <c>.redswf</c> archive at <c>mount://witcher3/swf/&lt;path&gt;/atlas.json</c>.</summary>
sealed class SwfAtlasChildLoader( SwfResourceLoader parent ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "swfatlas", Path );
		return parent.BuildAtlasJson();
	}
}

/// <summary>Returns the full Scaleform <c>CFX</c> display-list scene JSON for a <c>.redswf</c> archive at <c>mount://witcher3/swf/&lt;path&gt;/scene.json</c>.</summary>
sealed class SwfSceneChildLoader( SwfResourceLoader parent ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "swfscene", Path );
		return parent.BuildSceneJson();
	}
}

/// <summary>Builds a s&amp;box <see cref="Texture"/> from a parsed <see cref="SwfTextureEntry"/> using the same DDS path as <see cref="InlineXbmLoader"/>.</summary>
sealed class SwfTextureChildLoader( SwfTextureEntry swfTex ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "swftex", Path );

		var xbm = new Xbm
		{
			Width = swfTex.Width,
			Height = swfTex.Height,
			Compression = swfTex.Compression,
			RawFormat = swfTex.RawFormat,
			Mips = swfTex.Mips,
			ResidentData = swfTex.ResidentData,
		};

		if ( !xbm.TryToTextureEntry( swfTex.DebugName, out var entry, out var reason ) )
			throw new NotSupportedException( $"{swfTex.DebugName}: {reason}" );

		var pixels = xbm.TightPixels();

		if ( entry.FormatByte == TextureLayout.Gray8FormatByte )
		{
			pixels = TextureLayout.ExpandGray8( pixels );
			entry = entry with { FormatByte = TextureLayout.Rgba8FormatByte, UncompressedSize = (uint)pixels.Length };
		}

		return CachedTextureLoader.Build( entry, TextureKind.Texture2D, pixels );
	}
}
