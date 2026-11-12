using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>
/// vertex-survey [outDir]: classifies the vertex shader of every shader-metadata record of the colour graphs listed in shader_gen_worklist.tsv
/// (run shader-gen-worklist first, with the same TW3_SCRATCH). Partial of ShaderAlphaProbe because the tracer types are private to it.
/// Output: vs_features.tsv (one row per distinct vertex shader key), vs_by_graph.tsv (graph x tag x key), vs_uses.tsv (mesh uses per graph by skinned / path category).
/// Nothing written contains shader bytes or disassembly, only feature sets. Docs: docs\SHADER_VERTEX.md.
/// </summary>
static partial class ShaderAlphaProbe
{
	/// <summary>Everything the traced vertex stage of one shader key reads or computes.</summary>
	sealed class VsFeatures
	{
		public ulong Key;
		public int Instructions;
		public List<string> Inputs = new(), Outputs = new();
		public bool HasPosition;
		// reachable from each output: input semantics.component, constant-buffer cells, textures, buffer loads, math ops
		public SortedSet<string> PosInputs = new(), PosCbs = new(), PosOps = new(), PosBufs = new(), PosTex = new();
		public SortedSet<string> AllInputs = new(), AllCbs = new(), AllOps = new(), AllBufs = new(), AllTex = new();
		public SortedSet<string> DynCb = new();
		public string Class = "";
		public string Detail = "";
		public string Error = "";
	}

	static readonly HashSet<string> VsInterestingOps = new() { "sin", "cos", "tan", "frac", "floor", "exp2", "log2", "pow", "sqrt", "rsqrt", "ddx", "ddy", "select", "max", "min", "sat", "abs", "fdiv" };

	static void VsCollect( IEnumerable<ExprNode> roots, SortedSet<string> inputs, SortedSet<string> cbs, SortedSet<string> ops, SortedSet<string> bufs, SortedSet<string> tex, SortedSet<string> dyn )
	{
		foreach ( var n in Walk( roots ) )
		{
			switch ( n.K )
			{
				case "in": inputs.Add( n.S + "." + "xyzw"[(int)n.V] ); break;
				case "cb": cbs.Add( $"cb{n.Cls}[{n.R}].{"xyzw"[(int)n.V]}" ); break;
				case "tex": tex.Add( $"t{n.Cls}:{n.S}" ); break;
				case "leaf" when n.S.StartsWith( "buf(" ): bufs.Add( n.S ); break;
				case "leaf" when n.S == "dynamic-cb-index": dyn.Add( "dyn" ); break;
				case "op":
					if ( n.S.StartsWith( "cb" ) && n.S.EndsWith( "row" ) ) dyn.Add( n.S );
					else if ( VsInterestingOps.Contains( n.S ) ) ops.Add( n.S );
					break;
			}
		}
	}

	static readonly System.Text.RegularExpressions.Regex VsStandardCb = new( @"^cb2\[(0|1|2|8|9)\]|^cb1\[(36|4[5-8]|[0-3])\]\.", System.Text.RegularExpressions.RegexOptions.Compiled );

	/// <summary>Compact class string of one vertex stage, from the traced SV_Position expression: base (static / skinned / instanced / packed) plus deformation markers.</summary>
	static string VsClassify( VsFeatures r )
	{
		var tags = new List<string>();
		bool skinned = r.PosBufs.Count > 0 || r.PosInputs.Any( x => x.StartsWith( "BLENDWEIGHT" ) || x.StartsWith( "BLENDINDICES" ) );
		tags.Add( skinned ? "skinned" : "rigid" );
		if ( r.Inputs.Any( x => x.StartsWith( "INSTANCE_TRANSFORM0" ) ) ) tags.Add( "instanced" );
		if ( r.Inputs.Contains( "SV_VertexID0" ) ) tags.Add( "vertexid" );
		var nonStdCb = r.PosCbs.Where( c => !VsStandardCb.IsMatch( c ) ).ToList();
		bool time = nonStdCb.Any( c => c.StartsWith( "cb0[0]" ) );
		bool mat = nonStdCb.Any( c => c.StartsWith( "cb4[" ) );
		bool other = nonStdCb.Any( c => !c.StartsWith( "cb0[0]" ) && !c.StartsWith( "cb4[" ) );
		var ins = r.PosInputs.Select( x => x.Split( '.' )[0] ).Where( x => !x.StartsWith( "INSTANCE" ) && x != "POSITION0" && !x.StartsWith( "BLEND" ) ).Distinct().ToList();
		bool wave = r.PosOps.Contains( "sin" ) || r.PosOps.Contains( "cos" );
		bool noise = r.PosOps.Contains( "frac" ) || r.PosOps.Contains( "floor" );
		if ( r.PosTex.Count > 0 ) tags.Add( "tex-displace" );
		if ( wave ) tags.Add( "wave" );
		if ( noise ) tags.Add( "frac-noise" );
		if ( ins.Contains( "COLOR0" ) ) tags.Add( "vcolor" );
		if ( ins.Contains( "NORMAL0" ) ) tags.Add( "normal-offset" );
		if ( ins.Any( x => x.StartsWith( "TEXCOORD" ) ) ) tags.Add( "uv-driven" );
		if ( time ) tags.Add( "time" );
		if ( mat ) tags.Add( "matparam" );
		if ( other ) tags.Add( "othercb:" + string.Join( "/", nonStdCb.Where( c => !c.StartsWith( "cb0[0]" ) && !c.StartsWith( "cb4[" ) ).Select( c => c[..c.IndexOf( '.' )] ).Distinct() ) );
		return string.Join( "+", tags );
	}

	static VsFeatures VsAnalyze( ShaderMetaProbe.Cache c, ulong key )
	{
		var r = new VsFeatures { Key = key };
		try
		{
			var f = ParseIr( DisassemblePs( c, key ), "vs_main" );
			r.Instructions = f.All.Count;
			r.Inputs.AddRange( f.In );
			r.Outputs.AddRange( f.Out.Select( o => o.Name + o.Index ) );
			var tr = new Tracer( f ) { ModelMemory = true };
			var all = new List<ExprNode>(); var pos = new List<ExprNode>();
			foreach ( var g in f.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => (int.Parse( s.A[1] ), int.Parse( s.A[3] )) ) )
			{
				var last = g.Last();
				var node = tr.Opnd( last.A[4], last.AT[4] );
				all.Add( node );
				if ( g.Key.Item1 < f.Out.Count && f.Out[g.Key.Item1].Name == "SV_Position" ) { pos.Add( node ); r.HasPosition = true; }
			}
			VsCollect( pos, r.PosInputs, r.PosCbs, r.PosOps, r.PosBufs, r.PosTex, r.DynCb );
			var dummy = new SortedSet<string>();
			VsCollect( all, r.AllInputs, r.AllCbs, r.AllOps, r.AllBufs, r.AllTex, dummy );
			foreach ( var d in dummy ) r.DynCb.Add( d );
		}
		catch ( Exception e ) { r.Error = e.Message; }
		r.Class = r.Error == "" ? VsClassify( r ) : "error";
		return r;
	}

	sealed class VsUse { public int Uses, SkinnedUses; public Dictionary<string, int> Cats = new(); public Dictionary<string, int> CatsSkinned = new(); }

	static string VsPathCategory( string meshPath )
	{
		var p = meshPath.ToLowerInvariant().Replace( '/', '\\' );
		string[] folders = { "characters", "environment", "items", "monsters", "gameplay", "fx", "dlc", "living_world", "quests", "levels", "cutscenes", "weapons", "animals", "vehicles", "ui", "engine" };
		var first = p.Split( '\\' )[0];
		var cat = folders.Contains( first ) ? first : "other";
		if ( p.Contains( "grass" ) || p.Contains( "bush" ) || p.Contains( "tree" ) || p.Contains( "foliage" ) || p.Contains( "plant" ) || p.Contains( "flower" ) || p.Contains( "leaf" ) || p.Contains( "branch" ) || p.Contains( "fern" ) || p.Contains( "reed" ) || p.Contains( "crop" ) || p.Contains( "wheat" ) ) cat = "vegetation:" + cat;
		return cat;
	}

	static void VsResolve( BundleIndex index, Cr2wFile file, MaterialRef reference, ref string? graph, int depth )
	{
		if ( depth > 4 ) return;
		if ( reference.ImportPath is { } gi && gi.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) { graph ??= gi; return; }
		Cr2wFile owner = file;
		int chunkIndex;
		if ( reference.ChunkIndex >= 0 ) chunkIndex = reference.ChunkIndex;
		else if ( reference.ImportPath is { } path && path.EndsWith( ".w2mi", StringComparison.OrdinalIgnoreCase ) && index.TryGet( path, out var imported ) )
		{
			owner = Cr2wFile.Parse( imported.Bundle.Read( imported ) );
			chunkIndex = owner.Chunks.ToList().FindIndex( ch => ch.TypeName == "CMaterialInstance" );
			if ( chunkIndex < 0 ) return;
		}
		else return;
		var chunk = owner.Chunks[chunkIndex];
		if ( chunk.TypeName != "CMaterialInstance" ) return;
		var properties = Cr2wReader.ReadChunk( owner, chunk, out _ );
		if ( properties.Get( "baseMaterial" ) is Cr2wScalar { Integer: < 0 } b )
			VsResolve( index, owner, new MaterialRef( -1, owner.Imports[(int)-b.Integer - 1].Path ), ref graph, depth + 1 );
	}

	/// <summary>Mesh uses per graph, split into skinned (the material is drawn by a skinned chunk) and by mesh-path category. Cached in the scratch directory.</summary>
	static Dictionary<string, VsUse> VsScanUses( string dir )
	{
		var cache = Path.Combine( dir, "vs_uses.tsv" );
		var res = new Dictionary<string, VsUse>( StringComparer.OrdinalIgnoreCase );
		if ( File.Exists( cache ) )
		{
			foreach ( var l in File.ReadAllLines( cache ).Skip( 1 ) )
			{
				var p = l.Split( '\t' );
				var u = new VsUse { Uses = int.Parse( p[1] ), SkinnedUses = int.Parse( p[2] ) };
				foreach ( var kv in p[3].Split( ';', StringSplitOptions.RemoveEmptyEntries ) ) { var q = kv.Split( '=' ); u.Cats[q[0]] = int.Parse( q[1] ); }
				foreach ( var kv in p[4].Split( ';', StringSplitOptions.RemoveEmptyEntries ) ) { var q = kv.Split( '=' ); u.CatsSkinned[q[0]] = int.Parse( q[1] ); }
				res[p[0]] = u;
			}
			return res;
		}
		using var index = BundleIndex.Open( Bundles );
		int meshes = 0, uses = 0, noGraph = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); } catch { continue; }
			meshes++;
			var cat = VsPathCategory( path );
			for ( int i = 0; i < mesh.Materials.Count; i++ )
			{
				uses++;
				string? graph = null;
				try { VsResolve( index, mesh.File, mesh.Materials[i], ref graph, 0 ); } catch { }
				if ( graph is null ) { noGraph++; continue; }
				var key = BundleIndex.NormalizePath( graph ).ToLowerInvariant();
				if ( !res.TryGetValue( key, out var u ) ) res[key] = u = new VsUse();
				bool skinned = mesh.Chunks.Any( ch => ch.IsSkinned && ch.MaterialId == i );
				u.Uses++; u.Cats[cat] = u.Cats.GetValueOrDefault( cat ) + 1;
				if ( skinned ) { u.SkinnedUses++; u.CatsSkinned[cat] = u.CatsSkinned.GetValueOrDefault( cat ) + 1; }
			}
		}
		Console.WriteLine( $"scanned {meshes} meshes, {uses} material uses, {noGraph} without a graph" );
		var sb = new StringBuilder( "graph\tuses\tskinned_uses\tcategories\tskinned_categories\n" );
		foreach ( var kv in res.OrderBy( k => k.Key, StringComparer.Ordinal ) )
			sb.Append( $"{kv.Key}\t{kv.Value.Uses}\t{kv.Value.SkinnedUses}\t{string.Join( ";", kv.Value.Cats.OrderBy( x => x.Key, StringComparer.Ordinal ).Select( x => x.Key + "=" + x.Value ) )}\t{string.Join( ";", kv.Value.CatsSkinned.OrderBy( x => x.Key, StringComparer.Ordinal ).Select( x => x.Key + "=" + x.Value ) )}\n" );
		File.WriteAllText( cache, sb.ToString() );
		return res;
	}

	public static int VertexSurvey( string? outArg ) => WithStack( () =>
	{
		var dir = !string.IsNullOrEmpty( outArg ) ? outArg : Scratch;
		Directory.CreateDirectory( dir );
		var worklist = Path.Combine( dir, "shader_gen_worklist.tsv" );
		if ( !File.Exists( worklist ) ) { Console.WriteLine( "missing " + worklist + ": run shader-gen-worklist <dir> first" ); return 1; }
		var graphs = File.ReadAllLines( worklist ).Skip( 1 ).Select( l => l.Split( '\t' ) ).Where( p => p[2] == "colour" )
			.Select( p => (Graph: p[0].Replace( '/', '\\' ), Family: p[3], Wave: p[4], Uses: int.Parse( p[6] )) ).ToList();
		Console.WriteLine( $"{graphs.Count} colour graphs, {graphs.Sum( g => g.Uses )} mesh uses (wave 1: {graphs.Count( g => g.Wave == "1" )} graphs, {graphs.Where( g => g.Wave == "1" ).Sum( g => g.Uses )} uses)" );
		var uses = VsScanUses( dir );
		var c = LoadCache();
		var byGraph = c.Recs.GroupBy( r => NormPath( r.Path ) ).ToDictionary( g => g.Key, g => g.ToList() );
		var feats = new Dictionary<ulong, VsFeatures>();
		var sbG = new StringBuilder( "graph\tfamily\twave\tuses\tskinned_uses\ttag\tvs_key\tclass\n" );
		foreach ( var g in graphs )
		{
			var k = NormPath( g.Graph );
			if ( !byGraph.TryGetValue( k, out var recs ) ) { Console.WriteLine( "no records for " + g.Graph ); continue; }
			var u = uses.GetValueOrDefault( k.Replace( '\\', '/' ) ) ?? uses.GetValueOrDefault( k ) ?? new VsUse();
			foreach ( var rec in recs.Where( r => r.Keys[0] != 0 ).GroupBy( r => (r.Tag, r.Keys[0] ) ).Select( x => x.First() ).OrderBy( r => r.Tag ) )
			{
				if ( !feats.TryGetValue( rec.Keys[0], out var ft ) ) feats[rec.Keys[0]] = ft = VsAnalyze( c, rec.Keys[0] );
				sbG.AppendLine( $"{g.Graph}\t{g.Family}\t{g.Wave}\t{g.Uses}\t{u.SkinnedUses}\t{rec.Tag:X}\t{Hex( rec.Keys[0] )}\t{ft.Class}" );
			}
		}
		File.WriteAllText( Path.Combine( dir, "vs_by_graph.tsv" ), sbG.ToString() );
		var sbF = new StringBuilder( "vs_key\tclass\tinstructions\tinputs\toutputs\tpos_inputs\tpos_cbs\tpos_ops\tpos_bufs\tpos_tex\tall_inputs\tall_cbs\tall_ops\tall_tex\tdyn\terror\n" );
		foreach ( var ft in feats.Values.OrderBy( x => x.Key ) )
			sbF.AppendLine( string.Join( "\t", Hex( ft.Key ), ft.Class, ft.Instructions, string.Join( ",", ft.Inputs ), string.Join( ",", ft.Outputs ), string.Join( ",", ft.PosInputs ), string.Join( ",", ft.PosCbs ),
				string.Join( ",", ft.PosOps ), string.Join( ",", ft.PosBufs ), string.Join( ",", ft.PosTex ), string.Join( ",", ft.AllInputs ), string.Join( ",", ft.AllCbs ), string.Join( ",", ft.AllOps ), string.Join( ",", ft.AllTex ), string.Join( ",", ft.DynCb ), ft.Error ) );
		File.WriteAllText( Path.Combine( dir, "vs_features.tsv" ), sbF.ToString() );
		// summary: the class of the colour-tag vertex stage (first of tags 0x25, 0x21, 0x28, 0x29) per graph, summed over mesh uses
		var baseClass = new Dictionary<string, (int Graphs, int Uses, int Skinned, int Wave1Uses, List<string> Names)>();
		foreach ( var g in graphs )
		{
			if ( !byGraph.TryGetValue( NormPath( g.Graph ), out var recs ) ) continue;
			ShaderMetaProbe.Rec? pick = null;
			foreach ( var tg in new uint[] { 0x25, 0x21, 0x28, 0x29 } ) { pick = recs.Where( r => r.Tag == tg && r.Keys[0] != 0 ).OrderBy( r => r.Offset ).FirstOrDefault(); if ( pick is not null ) break; }
			if ( pick is null ) continue;
			var cls = feats[pick.Keys[0]].Class;
			var u = uses.GetValueOrDefault( NormPath( g.Graph ).Replace( (char)92, '/' ) ) ?? new VsUse();
			baseClass.TryGetValue( cls, out var a );
			a.Names ??= new();
			a.Names.Add( Path.GetFileNameWithoutExtension( g.Graph ) );
			baseClass[cls] = (a.Graphs + 1, a.Uses + g.Uses, a.Skinned + u.SkinnedUses, a.Wave1Uses + ( g.Wave == "1" ? g.Uses : 0 ), a.Names);
		}
		Console.WriteLine( "colour-tag vertex class per graph (graphs, mesh uses, skinned uses, wave-1 uses):" );
		foreach ( var kv in baseClass.OrderByDescending( k => k.Value.Uses ) )
			Console.WriteLine( $"  {kv.Value.Graphs,4} graphs {kv.Value.Uses,6} uses {kv.Value.Skinned,6} skinned {kv.Value.Wave1Uses,6} wave1 | {kv.Key} | {string.Join( ", ", kv.Value.Names.Take( 3 ) )}" );
		Console.WriteLine( $"{feats.Count} distinct vertex shaders analysed, {feats.Values.Count( x => x.Error != "" )} failed; wrote vs_features.tsv, vs_by_graph.tsv in {dir}" );
		return 0;
	} );

	/// <summary>vertex-survey-all [outDir]: the vertex stage of the colour tags (0x21, 0x25, 0x28, 0x29) of every graph in the metadata (800 paths), mesh-used or not. Writes vs_all_graphs.tsv.</summary>
	public static int VertexSurveyAll( string? outArg ) => WithStack( () =>
	{
		var dir = !string.IsNullOrEmpty( outArg ) ? outArg : Scratch;
		Directory.CreateDirectory( dir );
		var c = LoadCache();
		var feats = new Dictionary<ulong, VsFeatures>();
		var sb = new StringBuilder( "graph\ttag\tvs_key\tclass\tinstructions\n" );
		foreach ( var g in c.Recs.GroupBy( r => r.Path ).OrderBy( g => g.Key, StringComparer.Ordinal ) )
			foreach ( var rec in g.Where( r => r.Keys[0] != 0 && r.Tag is 0x21 or 0x25 or 0x28 or 0x29 or 0x2105 ).GroupBy( r => r.Tag ).Select( x => x.First() ).OrderBy( r => r.Tag ) )
			{
				if ( !feats.TryGetValue( rec.Keys[0], out var ft ) ) feats[rec.Keys[0]] = ft = VsAnalyze( c, rec.Keys[0] );
				sb.AppendLine( $"{g.Key}\t{rec.Tag:X}\t{Hex( rec.Keys[0] )}\t{ft.Class}\t{ft.Instructions}" );
			}
		File.WriteAllText( Path.Combine( dir, "vs_all_graphs.tsv" ), sb.ToString() );
		Console.WriteLine( $"{feats.Count} distinct vertex shaders, {feats.Values.Count( x => x.Error != "" )} failed" );
		return 0;
	} );
}
