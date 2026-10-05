using Tw3.Archive;
using Tw3.Audio;
using Tw3.Formats;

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

	string? _root;
	BundleIndex? _index;
	TextureCache? _textures;
	SoundCache? _sounds;
	CodebookLibrary? _codebooks;

	public BundleIndex Index => _index ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );
	public TextureCache Textures => _textures ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );
	public SoundCache Sounds => _sounds ?? throw new InvalidOperationException( "The Witcher 3 mount is not mounted" );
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


	readonly Dictionary<string, string?> _groundArrays = new();

	/// <summary>
	/// The ground diffuse texture array of the world a tile belongs to: the "diffuse" CTextureArray import of the world's own terrain_material.w2mg (next to the .w2w), as a depot path, or null.
	/// </summary>
	public string? GroundArrayFor( string tilePath )
	{
		_worldFiles ??= Index.Files.Where( f => f.Key.EndsWith( ".w2w", StringComparison.OrdinalIgnoreCase ) ).Select( f => (Directory: f.Key[..(f.Key.LastIndexOf( '/' ) + 1)], Entry: f.Value) ).ToList();
		var owner = _worldFiles.Where( w => tilePath.StartsWith( w.Directory, StringComparison.OrdinalIgnoreCase ) ).OrderByDescending( w => w.Directory.Length ).FirstOrDefault();
		if ( owner.Entry is null )
			return null;

		if ( _groundArrays.TryGetValue( owner.Directory, out var known ) )
			return known;

		string? found = null;
		if ( Index.TryGet( owner.Directory + "terrain_material.w2mg", out var graph ) )
		{
			var file = Tw3.CR2W.Cr2wFile.Parse( graph.Bundle.Read( graph ) );
			foreach ( var chunk in file.Chunks.Where( c => c.TypeName == "CMaterialParameterTextureArray" ) )
			{
				var tree = Tw3.CR2W.Cr2wReader.ReadChunk( file, chunk, out _ );
				if ( tree.Get( "parameterName" ) is Tw3.CR2W.Cr2wScalar { Text: "diffuse" } && tree.Get( "texture" ) is Tw3.CR2W.Cr2wScalar { Integer: < 0 and var handle } && -handle <= file.Imports.Count )
					found = BundleIndex.NormalizePath( file.Imports[(int)(-handle - 1)].Path );
			}
		}

		return _groundArrays[owner.Directory] = found;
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

	protected override void Initialize( InitializeContext context )
	{
		if ( !context.IsAppInstalled( AppId ) )
			return;

		_root = context.GetAppDirectory( AppId );
		if ( _root is null )
			return;

		IsInstalled = System.IO.Directory.Exists( Content0Dir );
	}

	string Content0Dir => Path.Combine( _root!, "content", "content0" );

	protected override Task Mount( MountContext context )
	{
		// Reads only the bundle TOCs (~366k entries) and the texture.cache tables, never payloads.
		_index = BundleIndex.Open( Path.Combine( Content0Dir, "bundles" ) );
		Log.Info( $"Indexed {_index.Files.Count} files in {_index.Bundles.Count} bundles ({_index.DuplicateCount} duplicates)" );

		_textures = TextureCache.Open( Path.Combine( Content0Dir, "texture.cache" ) );

		int flat = 0, cubes = 0, arrays = 0, skipped = 0;
		for ( var i = 0; i < _textures.Entries.Count; i++ )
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
			if ( !path.EndsWith( ".xbm", StringComparison.OrdinalIgnoreCase ) || cached.Contains( path ) )
				continue;

			context.Add( ResourceType.Texture, path, new InlineXbmLoader( file ) );
			inline++;
		}

		Log.Info( $"Registered textures: {flat} 2D, {cubes} cube, {arrays} array from texture.cache ({skipped} unsupported), {inline} inline .xbm" );

		RegisterSounds( context );

		// Static meshes: one lazy Model loader per .w2mesh (skinned and position-only meshes register too and fail when loaded).
		var meshes = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !path.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new MeshLoader( file ) );
			meshes++;
		}

		Log.Info( $"Registered {meshes} .w2mesh models" );

		// Animation sets: a skeleton plus animations, no geometry (for skinned parts to bone-merge onto).
		var anims = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !path.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new AnimLoader( file ) );
			anims++;
		}

		Log.Info( $"Registered {anims} .w2anims models" );

		// Terrain tiles: one model per .w2ter with the tile's vertices in world space.
		var tiles = 0;
		foreach ( var (path, file) in _index.Files )
		{
			if ( !path.EndsWith( ".w2ter", StringComparison.OrdinalIgnoreCase ) )
				continue;

			context.Add( ResourceType.Model, path, new TerrainTileLoader( file ) );
			tiles++;
		}

		Log.Info( $"Registered {tiles} .w2ter terrain tiles" );

		// Phase 1 test registration: the 220 files in xml.bundle, as plain text.
		var xml = _index.Bundles.FirstOrDefault( b => Path.GetFileName( b.Path ).Equals( "xml.bundle", StringComparison.OrdinalIgnoreCase ) );
		if ( xml is not null )
		{
			foreach ( var entry in xml.Entries )
				context.Add( ResourceType.Text, BundleIndex.NormalizePath( entry.Name ), new BundleTextLoader( entry ) );
		}

		IsMounted = true;
		return Task.CompletedTask;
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
		_sounds?.Dispose();
		_sounds = null;
		_textures?.Dispose();
		_textures = null;
		_index?.Dispose();
		_index = null;
	}
}

/// <summary>One Wwise audio file (a loose .wem, or a slice of a soundbank): converted to something the engine can play.</summary>
class WemLoader( SoundCacheEntry entry, int offset, int size ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		var wem = Host.Sounds.Read( entry, offset, size );

		if ( WwiseVorbis.IsWwiseVorbis( wem ) )
		{
			var ogg = WwiseVorbis.ToOgg( wem, Host.Codebooks, out var info );
			return SoundFile.FromOgg( Path, ogg, new SoundFile.LoadOptions { LoopStart = info.LoopStart ?? -1, LoopEnd = info.LoopEnd ?? 0 } );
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

			return SoundFile.FromPcm( Path, System.Runtime.InteropServices.MemoryMarshal.AsBytes( samples.AsSpan() ), new SoundFile.PcmOptions
			{
				Channels = channels,
				Rate = (uint)pcm.SampleRate,
				Bits = 16,
				LoopStart = pcm.LoopStart ?? -1,
				LoopEnd = pcm.LoopEnd ?? 0,
			} );
		}

		var tag = wem.Length >= 0x16 ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian( wem.AsSpan( 0x14 ) ) : 0;
		throw new NotSupportedException( $"{entry.Name}: audio codec 0x{tag:X4} isn't supported yet" );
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

	protected override object Load() => Build( entry, kind, Host.Textures.ReadPixels( entry ) );

	/// <summary>Builds the engine texture from cache-layout pixel data.</summary>
	public static Texture Build( TextureCacheEntry entry, TextureKind kind, byte[] pixels )
	{
		if ( kind == TextureKind.Texture2D )
			return TextureLoader.FromDds( Dds.Build( entry, pixels ) );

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
		var chain = TextureLayout.ChainSize( entry );
		var all = Host.ArrayPixels( entry );
		if ( all.Length != chain * entry.SliceCount )
			throw new InvalidDataException( $"{entry.Name}: {all.Length} bytes isn't {entry.SliceCount} x {chain}" );

		return TextureLoader.FromDds( Dds.Build( entry with { SliceCount = 1 }, TextureLayout.ArraySlice( entry, all, slice ) ) );
	}
}
