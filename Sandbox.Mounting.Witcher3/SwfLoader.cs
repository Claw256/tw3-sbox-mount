using System.Buffers.Binary;
using System.Globalization;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Mounts embedded <c>CSwfTexture</c> bitmaps from The Witcher 3 <c>.redswf</c> Scaleform archives lazily via
/// <see cref="ResourceLoader.ResolveChild"/> at <c>mount://witcher3/swf/&lt;pathWithoutExt&gt;/&lt;indexOrLinkageName&gt;.vtex</c>.
/// Only <c>.redswf</c> files that are actually requested are parsed.
/// </summary>
static class SwfLoader
{
	const string SwfExtension = ".redswf";
	internal const string SwfPrefix = "swf/";
	const string DefaultTestPath = "mount://witcher3/swf/gameplay/gui_new/swf/hud/hud_wolfstatbars/0.vtex";

	internal static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );
	static readonly object RegistryLock = new();
	static readonly List<SwfResourceLoader> RegisteredLoaders = [];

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
			foreach ( var (path, entry) in index.Files )
			{
				if ( !path.EndsWith( SwfExtension, StringComparison.OrdinalIgnoreCase ) )
					continue;

				var stem = path[..^SwfExtension.Length];
				var loader = new SwfResourceLoader( entry, path ) { Flags = ResourceFlags.DeveloperOnly };
				context.Add( ResourceType.Text, $"{SwfPrefix}{stem}", loader );
				RegisteredLoaders.Add( loader );
				count++;
			}
		}

		Log.Info( $"Registered {count} .redswf archives (lazy): mount://witcher3/{SwfPrefix}<path>/<index|linkageName>.vtex" );
	}

	/// <summary>Releases all cached parsed SWF texture tables on mount shutdown.</summary>
	public static void Shutdown()
	{
		lock ( RegistryLock )
		{
			foreach ( var loader in RegisteredLoaders )
				loader.ClearCache();

			RegisteredLoaders.Clear();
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

/// <summary>
/// Parent loader for one <c>.redswf</c> file registered at <c>mount://witcher3/swf/&lt;pathWithoutExt&gt;</c>.
/// Lazily parses its <c>CSwfTexture</c> chunks on first lookup and resolves <c>&lt;index&gt;.vtex</c> or
/// <c>&lt;linkageName&gt;.vtex</c> children as <see cref="ResourceType.Texture"/>.
/// </summary>
sealed class SwfResourceLoader( BundleEntry file, string normalizedPath ) : ResourceLoader<Witcher3Mount>
{
	const string VtexExtension = ".vtex";

	readonly object _lock = new();
	List<SwfTextureEntry>? _textures;
	Dictionary<string, SwfTextureEntry>? _byLinkage;

	(List<SwfTextureEntry> Textures, Dictionary<string, SwfTextureEntry> ByLinkage) EnsureParsed()
	{
		lock ( _lock )
		{
			if ( _textures is not null && _byLinkage is not null )
				return (_textures, _byLinkage);

			var raw = file.Bundle.Read( file );
			var cr2w = Cr2wFile.Parse( raw );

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

					var stem = System.IO.Path.GetFileNameWithoutExtension( parsed.LinkageName );
					if ( !string.IsNullOrWhiteSpace( stem ) )
						byLinkage.TryAdd( stem, parsed );
				}
			}

			_textures = textures;
			_byLinkage = byLinkage;
			return (textures, byLinkage);
		}
	}

	internal void ClearCache()
	{
		lock ( _lock )
		{
			_textures = null;
			_byLinkage = null;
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

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.Texture;

		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) )
			return null;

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
