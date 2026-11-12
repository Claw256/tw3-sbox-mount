using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>
/// shader-gen-worklist [outDir]: every (graph, tag) pair the generated shaders must cover, from the material uses of all .w2mesh files crossed with the shader metadata table.
/// shader-gen-registry [shaderDir] [outDir] [all]: the registry file the mount reads (docs\SHADERGEN_REGISTRY.md).
/// A material use is one entry of a mesh's material list (mesh, material index), resolved the way the mount's MeshLoader.Resolve does (first graph reached, first enableMask, depth limit 4),
/// then the graph's isMasked / canOverrideMasked / isTwoSided / blendMode.
/// Output directory: the first argument, else TW3_SCRATCH, else %TEMP%\tw3_shadergen. Never the repo.
/// </summary>
static class RegistryGen
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	/// <summary>One drawn variant: a graph with the draw flags the mount derives from it.</summary>
	sealed record Variant( string Graph, string Family, bool AlphaTest, bool TwoSided );

	sealed class Counts { public int Uses; public HashSet<string> MeshSet = new(); }

	sealed record GraphInfo( bool Masked, bool CanOverrideMasked, bool TwoSided, string BlendMode );

	sealed record Row( string Graph, uint Tag, string Family, string Role, int Uses, int Meshes, int AlphaUses, int TwoSidedUses, bool Available );

	static string Norm( string p ) => BundleIndex.NormalizePath( p ).ToLowerInvariant();

	/// <summary>Slug of the shared naming rule: lowercase, ".w2mg" removed, every non-alphanumeric character becomes _, trailing _ trimmed.</summary>
	public static string Slug( string graphPath )
	{
		var p = graphPath.ToLowerInvariant();
		if ( p.EndsWith( ".w2mg", StringComparison.Ordinal ) ) p = p[..^5];
		var sb = new StringBuilder( p.Length );
		foreach ( var ch in p ) sb.Append( ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : '_' );
		return sb.ToString().TrimEnd( '_' );
	}

	public static string ShaderName( string graphPath, uint tag ) => $"tw3_gen_{Slug( graphPath )}_{tag.ToString( "x" )}";

	static string OutDir( string? arg )
	{
		var d = !string.IsNullOrEmpty( arg ) ? arg : Environment.GetEnvironmentVariable( "TW3_SCRATCH" ) is { Length: > 0 } s ? s : Path.Combine( Path.GetTempPath(), "tw3_shadergen" );
		Directory.CreateDirectory( d );
		return d;
	}

	static string Family( string blendMode ) => blendMode switch { "RBM_AlphaBlend" => "blended", "RBM_Addtive" => "additive", _ => "opaque" };

	/// <summary>Mirror of MeshLoader.Resolve: graph path (first reached) and enableMask (first instance that has it).</summary>
	static void Resolve( BundleIndex index, Cr2wFile file, MaterialRef reference, ref string? graph, ref bool? enableMask, int depth )
	{
		if ( depth > 4 ) return;
		if ( reference.ImportPath is { } gi && gi.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) { graph ??= gi; return; }
		Cr2wFile owner = file;
		int chunkIndex;
		if ( reference.ChunkIndex >= 0 ) chunkIndex = reference.ChunkIndex;
		else if ( reference.ImportPath is { } path && path.EndsWith( ".w2mi", StringComparison.OrdinalIgnoreCase ) && index.TryGet( path, out var imported ) )
		{
			owner = Cr2wFile.Parse( imported.Bundle.Read( imported ) );
			chunkIndex = owner.Chunks.ToList().FindIndex( c => c.TypeName == "CMaterialInstance" );
			if ( chunkIndex < 0 ) return;
		}
		else return;
		var chunk = owner.Chunks[chunkIndex];
		if ( chunk.TypeName != "CMaterialInstance" ) return;
		var properties = Cr2wReader.ReadChunk( owner, chunk, out _ );
		if ( properties.Get( "enableMask" ) is Cr2wScalar mask ) enableMask ??= mask.Integer != 0;
		if ( properties.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } b )
			Resolve( index, owner, new MaterialRef( -1, owner.Imports[(int)-b.Integer - 1].Path ), ref graph, ref enableMask, depth + 1 );
	}

	static GraphInfo? ReadGraph( BundleIndex index, string path, Dictionary<string, GraphInfo?> memo )
	{
		var key = Norm( path );
		if ( memo.TryGetValue( key, out var m ) ) return m;
		GraphInfo? info = null;
		try
		{
			if ( index.TryGet( path, out var entry ) )
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
				if ( chunk is not null )
				{
					var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
					bool Flag( string n ) => tree.Get( n ) is Cr2wScalar { Integer: not 0 };
					info = new GraphInfo( Flag( "isMasked" ), Flag( "canOverrideMasked" ), Flag( "isTwoSided" ), ( tree.Get( "blendMode" ) as Cr2wScalar )?.Text ?? "" );
				}
			}
		}
		catch { }
		return memo[key] = info;
	}

	/// <summary>Scans every .w2mesh once: variant to counts.</summary>
	static Dictionary<Variant, Counts> Scan( BundleIndex index, out string summary, Dictionary<string, int>? directMeshes = null )
	{
		var result = new Dictionary<Variant, Counts>();
		var graphMemo = new Dictionary<string, GraphInfo?>();
		int meshes = 0, uses = 0, noGraph = 0, noGraphInfo = 0, parseFail = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); } catch { parseFail++; continue; }
			meshes++;
			if ( directMeshes is not null )
				foreach ( var gp in mesh.File.Imports.Select( im => Norm( im.Path ) ).Where( q => q.EndsWith( ".w2mg", StringComparison.Ordinal ) ).Distinct() )
					directMeshes[gp] = directMeshes.GetValueOrDefault( gp ) + 1;
			for ( int i = 0; i < mesh.Materials.Count; i++ )
			{
				uses++;
				string? graph = null; bool? enableMask = null;
				try { Resolve( index, mesh.File, mesh.Materials[i], ref graph, ref enableMask, 0 ); } catch { }
				if ( graph is null ) { noGraph++; continue; }
				var info = ReadGraph( index, graph, graphMemo );
				if ( info is null ) { noGraphInfo++; continue; }
				var alphaTest = info.Masked || ( info.CanOverrideMasked && enableMask == true );
				var v = new Variant( Norm( graph ), Family( info.BlendMode ), alphaTest, info.TwoSided );
				if ( !result.TryGetValue( v, out var c ) ) result[v] = c = new Counts();
				c.Uses++;
				c.MeshSet.Add( path );
			}
		}
		summary = $"{meshes} meshes ({parseFail} unparsable), {uses} material uses, {noGraph} without a resolvable graph, {noGraphInfo} with an unreadable graph";
		return result;
	}

	/// <summary>Graph path (normalised) to the tags that have a pixel shader in the metadata table.</summary>
	static Dictionary<string, HashSet<uint>> MetaTags()
	{
		var c = ShaderMetaProbe.Load();
		ShaderMetaProbe.Parse( c );
		if ( c.Stop != "" ) throw new InvalidDataException( "shader metadata parse stopped: " + c.Stop );
		var d = new Dictionary<string, HashSet<uint>>();
		foreach ( var r in c.Recs.Where( r => r.Keys[1] != 0 ) )
		{
			var k = Norm( r.Path );
			if ( !d.TryGetValue( k, out var s ) ) d[k] = s = new();
			s.Add( r.Tag );
		}
		return d;
	}

	/// <summary>The tag of the colour shader for a family: 0x25 (GBuffer) for opaque, 0x21 (forward; else 0x28, 0x29) for blended, additive and opaque graphs with no GBuffer pass; 0 when the metadata has none.</summary>
	static uint ColourTag( string family, HashSet<uint>? tags )
	{
		if ( tags is null ) return 0;
		if ( family == "opaque" && tags.Contains( 0x25 ) ) return 0x25u; // opaque graphs without a GBuffer pass (ghost_under, pbr_skin_simple) are forward-lit: fall through to 0x21
		foreach ( var t in new uint[] { 0x21, 0x28, 0x29 } ) if ( tags.Contains( t ) ) return t;
		return 0;
	}

	static bool WaveOne( string graph, string family ) => family != "opaque" || graph.Contains( "pbr_std" ) || graph.Contains( "tint_mask" );

	public static int Worklist( string? outArg )
	{
		var dir = OutDir( outArg );
		using var index = BundleIndex.Open( Bundles );
		var direct = new Dictionary<string, int>();
		var variants = Scan( index, out var summary, direct );
		Console.WriteLine( summary );
		var meta = MetaTags();

		var rows = new List<Row>();
		foreach ( var g in variants.GroupBy( kv => (kv.Key.Graph, kv.Key.Family) ) )
		{
			meta.TryGetValue( g.Key.Graph, out var tags );
			var tag = ColourTag( g.Key.Family, tags );
			var uses = g.Sum( kv => kv.Value.Uses );
			var meshes = g.SelectMany( kv => kv.Value.MeshSet ).Distinct().Count();
			var alpha = g.Where( kv => kv.Key.AlphaTest ).Sum( kv => kv.Value.Uses );
			var two = g.Where( kv => kv.Key.TwoSided ).Sum( kv => kv.Value.Uses );
			// The colour row is listed even without a pixel shader (tag 0, not available) so that gaps are visible.
			rows.Add( new Row( g.Key.Graph, tag, g.Key.Family, "colour", uses, meshes, alpha, two, tag != 0 ) );
			if ( alpha > 0 )
			{
				var maskMeshes = g.Where( kv => kv.Key.AlphaTest ).SelectMany( kv => kv.Value.MeshSet ).Distinct().Count();
				rows.Add( new Row( g.Key.Graph, 0x4023, g.Key.Family, "mask", alpha, maskMeshes, alpha, two, tags?.Contains( 0x4023 ) == true ) );
			}
		}
		rows = rows.OrderBy( r => WaveOne( r.Graph, r.Family ) ? 0 : 1 ).ThenByDescending( r => r.Uses ).ThenBy( r => r.Graph, StringComparer.Ordinal ).ThenBy( r => r.Tag ).ToList();

		var tsv = Path.Combine( dir, "shader_gen_worklist.tsv" );
		var sb = new StringBuilder();
		sb.AppendLine( "graph\ttag\trole\tfamily\twave\tshader\tmesh_uses\tmeshes\tavailable\tF_ALPHA_TEST_uses\tF_TRANSLUCENT_uses\tF_ADDITIVE_BLEND_uses\tF_RENDER_BACKFACES_uses" );
		foreach ( var r in rows )
			sb.AppendLine( string.Join( "\t", r.Graph, r.Tag == 0 ? "-" : r.Tag.ToString( "X" ), r.Role, r.Family, WaveOne( r.Graph, r.Family ) ? 1 : 2, r.Tag == 0 ? "-" : ShaderName( r.Graph, r.Tag ),
				r.Uses, r.Meshes, r.Available ? "yes" : "NO", r.AlphaUses, r.Family == "blended" ? r.Uses : 0, r.Family == "additive" ? r.Uses : 0, r.TwoSidedUses ) );
		File.WriteAllText( tsv, sb.ToString() );

		var colour = rows.Where( r => r.Role == "colour" ).ToList();
		Console.WriteLine( $"wrote {tsv}: {rows.Count} rows ({colour.Count} colour, {rows.Count - colour.Count} mask)" );
		foreach ( var f in new[] { "opaque", "blended", "additive" } )
		{
			var l = colour.Where( r => r.Family == f ).ToList();
			Console.WriteLine( $"  {f,-8} graphs {l.Count,4}  uses {l.Sum( r => r.Uses ),6}  without a pixel shader at the colour tag {l.Count( r => !r.Available )} ({l.Where( r => !r.Available ).Sum( r => r.Uses )} uses)" );
		}
		var bl = colour.Where( r => r.Family != "opaque" ).ToList();
		Console.WriteLine( $"  blended+additive: {bl.Count} graphs, {bl.Sum( r => r.Uses )} mesh uses (docs say 120 graphs, 606 meshes)" );
		// Reconciliation with the older count (shader-alpha-sweep: meshes whose file imports a blended graph directly)
		var blendedGraphs = bl.Select( r => r.Graph ).ToHashSet();
		var directBlended = direct.Where( kv => blendedGraphs.Contains( kv.Key ) ).ToList();
		Console.WriteLine( $"  blended graphs imported directly by a mesh file: {directBlended.Count} graphs, {directBlended.Sum( kv => kv.Value )} meshes (sweep: 120 / 606); reached only through .w2mi chains: {blendedGraphs.Count - directBlended.Count} graphs" );
		var wave = colour.Where( r => WaveOne( r.Graph, r.Family ) ).ToList();
		Console.WriteLine( $"  wave 1 (pbr_std / tint_mask opaque + all blended): {wave.Count} colour graphs, {wave.Sum( r => r.Uses )} uses" );
		foreach ( var key in new[] { "pbr_std", "tint_mask" } )
		{
			var l = colour.Where( r => r.Family == "opaque" && r.Graph.Contains( key ) ).ToList();
			Console.WriteLine( $"  opaque graphs containing '{key}': {l.Count} graphs, {l.Sum( r => r.Uses )} uses, {l.Sum( r => r.AlphaUses )} alpha-tested uses" );
		}
		foreach ( var r in colour.Where( r => r.Graph == @"engine\materials\graphs\pbr_std.w2mg" ) )
			Console.WriteLine( $"  engine\\materials\\graphs\\pbr_std: uses {r.Uses} meshes {r.Meshes} alpha-tested {r.AlphaUses} two-sided {r.TwoSidedUses} -> {ShaderName( r.Graph, r.Tag )}" );
		var clash = rows.Where( r => r.Tag != 0 ).GroupBy( r => ShaderName( r.Graph, r.Tag ) ).Where( g => g.Select( r => r.Graph ).Distinct().Count() > 1 ).ToList();
		Console.WriteLine( $"  shader name collisions: {clash.Count}" );
		foreach ( var g in clash.Take( 10 ) ) Console.WriteLine( "    " + g.Key + ": " + string.Join( " | ", g.Select( r => r.Graph ).Distinct() ) );
		return 0;
	}

	/// <summary>
	/// Registry: tw3_gen_registry.txt, tab separated, '#' lines are comments. One line per drawn variant: graphKey (lowercase, '/' separators, with .w2mg), flags (4 characters
	/// A = F_ALPHA_TEST, T = F_TRANSLUCENT, D = F_ADDITIVE_BLEND, B = F_RENDER_BACKFACES, '-' = off, e.g. "A---", "-T-B"), colour shader name (no .shader), mask shader name or '-'.
	/// Without the 'all' argument a line is written only when shaderDir\shader.shader exists (a generated, accepted shader).
	/// </summary>
	public static int Registry( string? shaderDirArg, string? outArg, bool all )
	{
		var shaderDir = OutDir( shaderDirArg );
		var dir = OutDir( outArg ?? shaderDirArg );
		using var index = BundleIndex.Open( Bundles );
		var variants = Scan( index, out var summary );
		Console.WriteLine( summary );
		var meta = MetaTags();
		var sb = new StringBuilder();
		sb.AppendLine( "# tw3_gen_registry: graphKey<TAB>flags(A=F_ALPHA_TEST T=F_TRANSLUCENT D=F_ADDITIVE_BLEND B=F_RENDER_BACKFACES)<TAB>shader<TAB>maskShader" );
		int lines = 0, skipped = 0;
		foreach ( var kv in variants.OrderBy( kv => kv.Key.Graph, StringComparer.Ordinal ).ThenBy( kv => kv.Key.AlphaTest ).ThenBy( kv => kv.Key.TwoSided ) )
		{
			var v = kv.Key;
			meta.TryGetValue( v.Graph, out var tags );
			var tag = ColourTag( v.Family, tags );
			if ( tag == 0 ) { skipped++; continue; }
			var shader = ShaderName( v.Graph, tag );
			if ( !all && !File.Exists( Path.Combine( shaderDir, shader + ".shader" ) ) ) { skipped++; continue; }
			var mask = v.AlphaTest && tags!.Contains( 0x4023 ) ? ShaderName( v.Graph, 0x4023 ) : "-";
			var flags = $"{( v.AlphaTest ? 'A' : '-' )}{( v.Family != "opaque" ? 'T' : '-' )}{( v.Family == "additive" ? 'D' : '-' )}{( v.TwoSided ? 'B' : '-' )}";
			sb.AppendLine( $"{v.Graph.Replace( (char)92, '/' )}\t{flags}\t{shader}\t{mask}" );
			lines++;
		}
		var path = Path.Combine( dir, "tw3_gen_registry.txt" );
		File.WriteAllText( path, sb.ToString() );
		Console.WriteLine( $"wrote {path}: {lines} lines, {skipped} variants skipped (no pixel shader at the colour tag{( all ? "" : ", or no generated .shader in " + shaderDir )})" );
		return 0;
	}
}
