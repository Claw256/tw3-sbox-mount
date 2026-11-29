using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts embedded <c>CSwfTexture</c> bitmaps and Scaleform <c>CFX</c> atlas metadata from The Witcher 3 <c>.redswf</c>
/// Scaleform archives lazily via <see cref="ResourceLoader.ResolveChild"/> at:
/// <list type="bullet">
///   <item><c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/&lt;indexOrLinkageName&gt;.vtex</c> (<see cref="ResourceType.Texture"/>)</item>
///   <item><c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/atlas.json</c> (<see cref="ResourceType.Text"/>)</item>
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

		Log.Info( $"Registered {count} .redswf archives (lazy): mount://witcher3/{SwfPrefix}<path>/<index|linkageName>.vtex, atlas.json" );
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

/// <summary>
/// Parent loader for one <c>.redswf</c> file registered at <c>mount://witcher3/swf/&lt;pathWithoutExt&gt;</c>.
/// Lazily parses its <c>CSwfTexture</c> chunks and <c>CSwfResource</c> <c>CFX</c> stream on first lookup and resolves:
/// <list type="bullet">
///   <item><c>&lt;index&gt;.vtex</c> or <c>&lt;linkageName&gt;.vtex</c> as <see cref="ResourceType.Texture"/></item>
///   <item><c>atlas.json</c> as <see cref="ResourceType.Text"/></item>
/// </list>
/// </summary>
sealed class SwfResourceLoader( BundleEntry file, string normalizedPath, string stem ) : ResourceLoader<Witcher3Mount>
{
	const string VtexExtension = ".vtex";
	const string AtlasFileName = "atlas.json";

	readonly object _lock = new();
	List<SwfTextureEntry>? _textures;
	Dictionary<string, SwfTextureEntry>? _byLinkage;
	SwfAtlasData? _atlas;
	string? _atlasJson;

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

	internal void ClearCache()
	{
		lock ( _lock )
		{
			_textures = null;
			_byLinkage = null;
			_atlas = null;
			_atlasJson = null;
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
