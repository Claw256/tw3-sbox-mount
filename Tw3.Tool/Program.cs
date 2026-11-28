using System.Diagnostics;
using Tw3.Archive;

// Dev tool for inspecting and verifying a Witcher 3 install. Run from the workspace root
// (some commands find Tw3.Core\Audio relative to the current directory). See docs\TOOLS.md for what each command does.
//   Bundles:   scan, verify, dupes, exts, cat <path> [out], xbm-info <path>, xbm-scan
//   Textures:  tex-sweep, tex-png, tex-list, tex-slices, tex-slice, tex-means, tex-cubelayouts, tex-cubesheet,
//              tex-cubemeans, tex-halfmeans, tex-probe10, tex-probe10stats, bc-verify
//   Sound:     snd-scan, snd-info, vorbis-scan, bank-scan, bank-prefetch, opus-scan/-wav/-dump, ptadpcm-scan/-wav/-dump

var command = args.Length > 0 ? args[0] : "scan";
var dir = args.Length > 1
	? args[1]
	: @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

var content0 = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0";

// Tw3.Tool tex-sweep                  - inflate every texture in texture.cache
// Tw3.Tool tex-png <name> <out.png>   - decode the first texture whose path contains <name>
if ( command == "ccache-info" ) return CollisionCacheProbe.Info( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 5 );
if ( command == "ccache-sweep" ) return CollisionCacheProbe.Sweep();
if ( command == "ccache-bounds" ) return CollisionCacheProbe.Bounds( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : int.MaxValue );
if ( command == "ccache-capsules" ) return CollisionCacheProbe.Capsules( args.Length > 1 ? int.Parse( args[1] ) : 15 );
if ( command == "ccache-world" ) return CollisionCacheProbe.World( args[1] );
if ( command == "ccache-obj" ) return CollisionCacheProbe.Obj( args[1], args[2] );
if ( command == "tex-sweep" ) return TextureDebug.Sweep( Path.Combine( content0, "texture.cache" ) );
if ( command == "tex-png" ) return TextureDebug.DumpPng( Path.Combine( content0, "texture.cache" ), args[1], args[2] );

if ( command == "tex-cubesheet" ) return TextureDebug.CubeSheets( Path.Combine( content0, "texture.cache" ), args[1], args[2] );
if ( command == "tex-cubelayouts" ) return TextureDebug.CubeLayouts( Path.Combine( content0, "texture.cache" ) );
if ( command == "bc-verify" ) return BcVerify.Run( Path.Combine( content0, "texture.cache" ), args[1], @"C:\ProgramData\chocolatey\bin\ffmpeg.exe" );
if ( command == "tex-halfmeans" ) return TextureDebug.HalfMeans( Path.Combine( content0, "texture.cache" ), args[1] );
if ( command == "tex-cubemeans" ) return TextureDebug.CubeMeans( Path.Combine( content0, "texture.cache" ), args[1] );
if ( command == "tex-means" ) return TextureDebug.Means( Path.Combine( content0, "texture.cache" ), args[1] );
if ( command == "tex-list" ) return TextureDebug.List( Path.Combine( content0, "texture.cache" ), args[1] );
if ( command == "tex-probe10stats" ) return TextureDebug.Probe10Stats( Path.Combine( content0, "texture.cache" ) );
if ( command == "tex-probe10" ) return TextureDebug.Probe10( Path.Combine( content0, "texture.cache" ), args[1] );
if ( command == "tex-slice" ) return TextureDebug.DumpSlice( Path.Combine( content0, "texture.cache" ), args[1], int.Parse( args[2] ), args[3] );
if ( command == "tex-slices" ) return SliceDebug.Run( Path.Combine( content0, "texture.cache" ) );
if ( command == "shader-cache-list" ) return ShaderCacheProbe.List( args[1], args.Length > 2 ? int.Parse( args[2] ) : 5 );
if ( command == "shader-cache-dump" ) return ShaderCacheProbe.Dump( args[1], args[2] );
if ( command == "shader-cache-extract" ) return ShaderCacheProbe.Extract( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 0 );
if ( command == "shader-meta-list" ) return ShaderMetaProbe.List( args[1], args.Length > 2 ? int.Parse( args[2] ) : 20 );
if ( command == "shader-meta-verify" ) return ShaderMetaProbe.Verify();
if ( command == "shader-meta-tags" ) return ShaderMetaProbe.Tags();
if ( command == "shader-meta-extract" ) return ShaderMetaProbe.Extract( args[1], args.Skip( 2 ).ToArray() );
if ( command == "shader-alpha" ) return ShaderAlphaProbe.Run( args[1], args.Length > 2 ? args[2] : null );
if ( command == "shader-alpha-sweep" ) return ShaderAlphaProbe.Sweep();
if ( command == "shader-alpha-verify" ) return ShaderAlphaProbe.Verify( args.Skip( 1 ).ToArray() );
if ( command == "shader-dump" ) return ShaderAlphaProbe.Dump( args[1], args[2], args[3], args.Length > 4 ? int.Parse( args[4] ) : 1500, args.Length > 5 ? int.Parse( args[5] ) : 60, args.Length > 6 ? int.Parse( args[6] ) : 0 );
if ( command == "shader-gen" ) return ShaderGenCommand.Run( args );
if ( command == "shader-gen-sweep" ) return ShaderGenCommand.Sweep( args );
if ( command == "shader-gen-verify" ) return GenVerify.Run( args[1], args[2], args.Length > 3 ? args[3] : null );
if ( command == "shader-gen-verify-all" ) return GenVerify.RunAll( args[1] );
if ( command == "shader-gen-hlsl-check" ) return HlslCheck.Run( args );
if ( command == "shader-gen-export" ) return GenVerify.Export( args[1], args[2], args[3] );
if ( command == "shader-gen-worklist" ) return RegistryGen.Worklist( args.Length > 1 ? args[1] : null );
if ( command == "shader-gen-registry" ) return RegistryGen.Registry( args.Length > 1 ? args[1] : null, args.Length > 2 ? args[2] : null, args.Length > 3 && args[3] == "all" );
if ( command == "shader-mask-sweep" ) return ShaderAlphaProbe.MaskSweep( args.Length > 1 ? args[1] : "4023" );
if ( command == "mat-param-stats" ) return MatParamStatsProbe.Run( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 20, args.Length > 3 ? args[3].Split( (char)44 ) : null );
if ( command == "shader-static-scan" ) return ShaderCacheProbe.StaticScan( args[1] );
if ( command == "vertex-survey" ) return ShaderAlphaProbe.VertexSurvey( args.Length > 1 ? args[1] : null );
if ( command == "vertex-survey-all" ) return ShaderAlphaProbe.VertexSurveyAll( args.Length > 1 ? args[1] : null );
if ( command == "const-trace" ) return ShaderAlphaProbe.ConstTraceRun( args[1], args[2], args[3], int.Parse( args[4] ), int.Parse( args[5] ), args.Length > 6 ? int.Parse( args[6] ) : -1, args.Length > 7 ? int.Parse( args[7] ) : 3, args.Length > 8 ? int.Parse( args[8] ) : 3 );
if ( command == "const-probe" ) return ShaderAlphaProbe.ConstProbeRun( args[1], args.Length > 2 ? args[2] : null );
if ( command == "light-ref-verify" ) return LightingVerify.Run( args.Length > 1 ? int.Parse( args[1] ) : 24, args.Length > 2 ? args[2] : "6650410c" );
if ( command == "light-ir" ) return LightingIr.ListCommand( args[1], args.Length > 2 ? args[2] : null );
if ( command == "light-survey" || command == "light-export" ) return LightProbe.Run( args );
if ( command == "shader-gen-selftest" ) return ShaderGenSelfTest.Run( args );
if ( command == "shader-paths" ) return ShaderPathsProbe.Run( args.Length > 1 ? args[1] : "" );
if ( command == "shader-mask-flags" ) return ShaderPathsProbe.MaskFlags();
if ( command == "graph-scalar-defaults" ) return GraphScalarDefaultsProbe.Run();

if ( command == "vorbis-scan" ) return VorbisDebug.Scan( Path.Combine( content0, "soundspc.cache" ), Path.Combine( Directory.GetCurrentDirectory(), "Tw3.Core", "Audio" ), args.Length > 1 ? args[1] : null, args.Length > 2 && args[2] == "all" );
if ( command == "bank-prefetch" ) return VorbisDebug.Prefetch( Path.Combine( content0, "soundspc.cache" ) );
if ( command == "bank-scan" ) return VorbisDebug.BankScan( Path.Combine( content0, "soundspc.cache" ), Path.Combine( Directory.GetCurrentDirectory(), "Tw3.Core", "Audio" ) );
if ( command == "ptadpcm-scan" ) return PtadpcmDebug.Scan( Path.Combine( content0, "soundspc.cache" ) );
if ( command == "ptadpcm-wav" ) return PtadpcmDebug.Wav( Path.Combine( content0, "soundspc.cache" ), args[1], args[2], args[3] );
if ( command == "ptadpcm-dump" ) return PtadpcmDebug.Dump( Path.Combine( content0, "soundspc.cache" ), args.Length > 1 ? int.Parse( args[1] ) : 3 );
if ( command == "snd-info" ) return SoundDebug.Info( Path.Combine( content0, "soundspc.cache" ), args.Skip( 1 ).ToArray() );
if ( command == "snd-scan" ) return SoundDebug.Scan( Path.Combine( content0, "soundspc.cache" ), @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
if ( command == "opus-scan" || command == "opus-wav" || command == "opus-dump" ) return OpusDebug.Run( command, args, Path.Combine( content0, "soundspc.cache" ) );
if ( command == "xbm-info" )
{
	using var idx = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
	var bytes = idx.Read( args[1] );
	var x = Tw3.Formats.Xbm.Parse( bytes );
	Console.WriteLine( $"{bytes.Length} bytes: {x.Width}x{x.Height} compression={x.Compression} format={x.RawFormat} group={x.TextureGroup} residentMip={x.ResidentMipIndex} key={x.CacheKey:X8}" );
	Console.WriteLine( $"mips={x.Mips.Count}: " + string.Join( ", ", x.Mips.Select( m => $"{m.Width}x{m.Height}/pitch {m.Pitch}" ) ) + $"  resident={x.ResidentData.Length}" );
	return 0;
}
if ( command == "terrain-sweep" ) return TerrainProbe.Sweep();
if ( command == "terrain-world" ) return TerrainProbe.World( args[1], args.Length > 2 ? args[2] : null );
if ( command == "terrain-stitch" ) return TerrainProbe.Stitch( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 16 );
if ( command == "terrain-tile" ) return TerrainProbe.Tile( args[1], args[2] );
if ( command == "ls" ) return Cr2wDebug.List( args[1], args.Length > 2 ? int.Parse( args[2] ) : 30 );
if ( command == "rc-dump" ) return RenderChunkDebug.Run( args[1], int.Parse( args[2] ), int.Parse( args[3] ) );
if ( command == "rc-table" ) return RenderChunkDebug2.Run( args[1] );
if ( command == "cr2w-sweep" ) return Sweeps.Cr2w( args[1] );
if ( command == "mesh-sweep" ) return Sweeps.Mesh( args.Length > 1 ? int.Parse( args[1] ) : int.MaxValue );
if ( command == "collision-hulls" ) return HullProbe.Run( args[1], args.Length > 2 ? int.Parse( args[2] ) : 200 );
if ( command == "uv-stretch" ) return UvProbe.Run( args[1] );
if ( command == "uv-handed" ) return HandednessProbe.Run( args[1], args.Length > 2 ? int.Parse( args[2] ) : 200 );
if ( command == "uv-collapse" ) return UvCollapseProbe.Run( args[1], args.Length > 2 ? float.Parse( args[2], System.Globalization.CultureInfo.InvariantCulture ) : 0.005f, args.Length > 3 ? float.Parse( args[3], System.Globalization.CultureInfo.InvariantCulture ) : 0.02f );
if ( command == "uv-aniso" ) return UvAnisotropyProbe.Run( args[1], args.Length > 2 ? float.Parse( args[2], System.Globalization.CultureInfo.InvariantCulture ) : 0.01f );
if ( command == "mesh-info" ) return MeshInfo.Run( args[1] );
if ( command == "skin-probe" ) return SkinProbe.Run( args[1] );
if ( command == "anim-verify" ) return AnimVerify.Run( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "anim-bad" ) return AnimBad.Run( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 40 );
if ( command == "anim-dump" ) return AnimDump.Run( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 0, args.Length > 4 ? int.Parse( args[4] ) : 999 );
if ( command == "anim-bufs" ) return AnimBufs.Run( args[1], args[2] );
if ( command == "anim-bufmap" ) return AnimBufMap.Run( args[1] );
if ( command == "anim-hex" ) return AnimHex.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-shift" ) return AnimShift.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-fallback" ) return AnimFallback.Run( args[1], args[2], args.Length > 3 ? int.Parse( args[3] ) : 0, args.Length > 4 ? int.Parse( args[4] ) : 999 );
if ( command == "anim-find" ) return AnimFind.Run( args[1], args[2], int.Parse( args[3] ), int.Parse( args[4] ) );
if ( command == "anim-keys" ) return AnimKeys.Run( args[1], args[2], int.Parse( args[3] ), args.Length > 4 ? int.Parse( args[4] ) : 40 );
if ( command == "anim-junk" ) return AnimJunk.Run();
if ( command == "anim-quant" ) return AnimQuant.Run( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "anim-sign" ) return AnimSign.Run();
if ( command == "anim-sign2" ) return AnimSign2.Run();
if ( command == "anim-floats" ) return AnimFloats.Run( args.Length > 1 ? int.Parse( args[1] ) : 15 );
if ( command == "anim-fac" ) return AnimFac.Run();
if ( command == "anim-plausible" ) return AnimPlausible.Run( args.Length > 1 ? args[1] : "" );
if ( command == "anim-sweep" ) return AnimProbe.Sweep( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "anim-probe" ) return AnimProbe.Run( args[1], args.Length > 2 ? int.Parse( args[2] ) : -1, args.Length > 3 ? int.Parse( args[3] ) : 6 );
if ( command == "blend-instances" ) return SkinProbe.BlendInstances();
if ( command == "blend-params" ) return SkinProbe.BlendParams();
if ( command == "blend-meshes" ) return SkinProbe.BlendMeshes();
if ( command == "graph-props" ) return SkinProbe.GraphProps();
if ( command == "chunk-overlap" ) return SkinProbe.ChunkOverlap( args[1], int.Parse( args[2] ), int.Parse( args[3] ) );
if ( command == "lod-info" ) return SkinProbe.LodInfo( args[1] );
if ( command == "rig-sweep" ) return RigProbe.Sweep();
if ( command == "rig-match" ) return RigProbe.Match( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "skel-check" ) return SkelCheck.Run( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "array-layout" ) return ArrayLayout.Run( args[1], args.Length > 2 ? int.Parse( args[2] ) : 6 );
if ( command == "terrain-control" ) return TerrainControl.Run( args[1], args[2..] );
if ( command == "terrain-orient" ) return TerrainOrient.Run( args[1], args.Length > 2 ? int.Parse( args[2] ) : 20000 );
if ( command == "rig-find" ) return RigFind.Run( args[1] );
if ( command == "skin-stick" ) return SkinStick.Run( args[1], args[2..] );
if ( command == "anim-pose" ) return AnimPose.Run( args[1], args[2], args.Length > 3 ? float.Parse( args[3] ) : 0, args.Length > 4 ? args[4] : "" );
if ( command.StartsWith( "clip-", StringComparison.Ordinal ) ) return ClipProbe.Run( args );
if ( command == "rig-dump" ) return RigDump.Run( args[1], args.Length > 2 ? args[2] : "" );
if ( command == "skel-mesh" ) return SkelCheckMesh.Run( args[1] );
if ( command == "anim-list" ) return SkelCheck.AnimList( args.Length > 1 ? args[1] : "", args.Length > 2 ? int.Parse( args[2] ) : 20 );
if ( command == "skin-sweep" ) return SkinProbe.Sweep( args.Length > 1 ? int.Parse( args[1] ) : 0 );
if ( command == "mat-dump" ) return MatDebug.Run( args[1] );
if ( command == "mat-sweep" ) return MatSweep.Run( args[1] );
if ( command == "mesh-png" ) return MeshView.Png( args[1], args[2] );
if ( command == "mesh-obj" ) return MeshView.Obj( args[1], args[2] );
if ( command == "cr2w-dump" ) return Cr2wDebug.Dump( args[1] );
if ( command.StartsWith( "world-" ) ) return WorldProbe.Run( args );
if ( command.StartsWith( "sky-" ) ) return SkyProbe.Run( args );
if ( command.StartsWith( "entity-" ) ) return EntityProbe.Run( args );
if ( command.StartsWith( "npc-" ) ) return NpcProbe.Run( args );
if ( command.StartsWith( "foliage-" ) || command.StartsWith( "srt-" ) ) return FoliageProbe.Run( args );
if ( command == "place-instancing" ) return PlacementInstancingProbe.Run( args );
if ( command.StartsWith( "env-" ) ) return EnvProbe.Run( args );
if ( command.StartsWith( "envx-" ) ) return EnvExportProbe.Run( args );
if ( command.StartsWith( "water-" ) ) return WaterProbe.Run( args );
if ( command.StartsWith( "script-" ) ) return ScriptSurvey.Run( args );
if ( command.StartsWith( "strings-" ) ) return StringsProbe.Run( args );
if ( command.StartsWith( "player-" ) ) return PlayerDataProbe.Run( args );
if ( command.StartsWith( "quest-" ) ) return QuestProbe.Run( args );
if ( command.StartsWith( "defs-" ) ) return DefsProbe.Run( args );
if ( command.StartsWith( "char-" ) ) return CharacterProbe.Run( args );
if ( command.StartsWith( "data-" ) ) return DataExportProbe.Run( args );
if ( command == "xbm-scan" ) return XbmScan.Run( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles", Path.Combine( content0, "texture.cache" ) );

// Tw3.Tool exts               - file counts by extension across all bundles
// Tw3.Tool cat <path> [out]     - print a hex dump (or save) of a file from the bundles
if ( command == "exts" || command == "cat" )
{
	using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
	if ( command == "exts" )
	{
		foreach ( var g in index.Files.GroupBy( f => Path.GetExtension( f.Key ).ToLowerInvariant() ).OrderByDescending( g => g.Count() ).Take( 40 ) )
			Console.WriteLine( $"  {g.Count(),8}  {g.Key,-14} {g.Sum( f => (long)f.Value.Size ) / (1024 * 1024),7} MiB" );
		var xbm = index.Files.Where( f => f.Key.EndsWith( ".xbm", StringComparison.OrdinalIgnoreCase ) ).Select( f => f.Value ).ToList();
		Console.WriteLine( $"\n.xbm in bundles: {xbm.Count}, sizes min {xbm.Min( e => e.Size )} median {xbm.OrderBy( e => e.Size ).ElementAt( xbm.Count / 2 ).Size} max {xbm.Max( e => e.Size )}" );
		var cacheNames = TextureCache.Open( Path.Combine( content0, "texture.cache" ) ).Entries.Select( e => BundleIndex.NormalizePath( e.Name ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		Console.WriteLine( $"of those, with a same-named entry in texture.cache: {xbm.Count( e => cacheNames.Contains( BundleIndex.NormalizePath( e.Name ) ) )}" );
		var embedded = xbm.Where( e => !cacheNames.Contains( BundleIndex.NormalizePath( e.Name ) ) ).OrderByDescending( e => e.Size ).ToList();
		Console.WriteLine( $"embedded .xbm (no cache entry): {embedded.Count}; largest/smallest:" );
		foreach ( var e in embedded.Take( 5 ).Concat( embedded.TakeLast( 3 ) ) )
			Console.WriteLine( $"  {e.Size,9}  {e.Name}" );
		Console.WriteLine( "sample .xbm names: " + string.Join( " | ", xbm.Take( 4 ).Select( e => e.Name ) ) );
		return 0;
	}

	var data = index.Read( args[1] );
	if ( args.Length > 2 ) { File.WriteAllBytes( args[2], data ); Console.WriteLine( $"wrote {data.Length} bytes" ); return 0; }
	for ( var i = 0; i < (data.Length <= 4096 ? data.Length : 0x200); i += 16 )
		Console.WriteLine( $"{i:X4}: " + string.Join( " ", data.Skip( i ).Take( 16 ).Select( b => $"{b:X2}" ) ) + "  " + new string( data.Skip( i ).Take( 16 ).Select( b => b >= 32 && b < 127 ? (char)b : '.' ).ToArray() ) );
	Console.WriteLine( $"({data.Length} bytes)" );
	return 0;
}

// Tw3.Tool dupes - analyse paths that occur in more than one bundle
if ( command == "dupes" ) return Dupes.Run( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );

var files = Directory.GetFiles( dir, "*.bundle" ).OrderBy( f => f, StringComparer.OrdinalIgnoreCase ).ToArray();
Console.WriteLine( $"{files.Length} bundles in {dir}" );

return command switch
{
	"scan" => Scan( files ),
	"verify" => Verify( files ),
	_ => Fail( $"unknown command '{command}'" ),
};

static int Fail( string message )
{
	Console.Error.WriteLine( message );
	return 2;
}

static int Scan( string[] files )
{
	var tally = new SortedDictionary<BundleCompression, (long count, long bytes)>();
	long total = 0;

	foreach ( var file in files )
	{
		using var bundle = BundleFile.Open( file );
		Console.WriteLine( $"{Path.GetFileName( file ),-40} v{bundle.Version} {bundle.Entries.Count,8} entries {bundle.Length / (1024 * 1024),8} MiB" );

		foreach ( var e in bundle.Entries )
		{
			tally.TryGetValue( e.Compression, out var t );
			tally[e.Compression] = (t.count + 1, t.bytes + e.Size);
			total++;
		}
	}

	Console.WriteLine( $"\n{total} entries total. Compression ids in use:" );
	foreach ( var (c, t) in tally )
		Console.WriteLine( $"  {c,-8} {t.count,9} entries {t.bytes / (1024 * 1024),9} MiB uncompressed" );

	return 0;
}

static int Verify( string[] files )
{
	var watch = Stopwatch.StartNew();
	long ok = 0, failed = 0, unsupported = 0;
	var failures = new Dictionary<string, int>();

	foreach ( var file in files )
	{
		using var bundle = BundleFile.Open( file );
		long bundleOk = 0, bundleBad = 0;

		foreach ( var e in bundle.Entries )
		{
			try
			{
				var data = bundle.Read( e );
				if ( Crc32.Compute( data ) != e.Crc32 )
					throw new InvalidDataException( "CRC32 mismatch" );
				bundleOk++;
			}
			catch ( NotSupportedException )
			{
				unsupported++;
			}
			catch ( Exception ex )
			{
				bundleBad++;
				var key = $"{e.Compression}: {ex.GetType().Name}: {ex.Message}";
				failures[key] = failures.GetValueOrDefault( key ) + 1;
				if ( bundleBad <= 3 )
					Console.WriteLine( $"  FAIL {Path.GetFileName( file )} {e.Name} ({e.Compression}) {ex.Message}" );
			}
		}

		ok += bundleOk;
		failed += bundleBad;
		Console.WriteLine( $"{Path.GetFileName( file ),-40} ok {bundleOk,8} bad {bundleBad,6}  [{watch.Elapsed:mm\\:ss}]" );
	}

	Console.WriteLine( $"\nverified ok {ok}, failed {failed}, unsupported {unsupported}" );
	foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ) )
		Console.WriteLine( $"  {n,8}  {k}" );

	return failed == 0 ? 0 : 1;
}
