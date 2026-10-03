using System.Diagnostics;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Investigation aid for skinned meshes: raw renderChunks entries and the first bytes of each vertex stream.</summary>
static class SkinProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool skin-sweep [max]: decode every skinned mesh and check the layout against the packed chunk table, the buffers, the bounds and the inverse bind matrices
	public static int Sweep( int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var problems = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		void Problem( string key, string path ) { problems[key] = problems.GetValueOrDefault( key ) + 1; examples.TryAdd( key, path ); }

		var vertexTypes = new Dictionary<string, int>();
		var bonesPerVertex = new Dictionary<string, int>();
		var boneCounts = new Dictionary<int, int>();
		var formats = new Dictionary<string, int>();
		var lodPatterns = new Dictionary<string, int>();
		int sharedIndices = 0, sharedFourth = 0, noBoneMeshes = 0;
		int files = 0, skinned = 0, chunksChecked = 0, shadow = 0;
		long vertices = 0;
		double worstBind = 0, worstWeightSum = 255;
		float worstBounds = 0;
		var weightSumMin = 255;
		var sw = Stopwatch.StartNew();

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && files >= max ) break;
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); }
			catch ( NotSupportedException ex ) { Problem( "skipped: " + ex.Message, path ); continue; }
			catch ( Exception ex ) { Problem( "parse: " + ex.Message.Split( ':' )[0], path ); continue; }
			if ( !mesh.IsSkinned ) { Problem( "not skinned", path ); continue; }

			files++;
			skinned++;
			boneCounts[mesh.BoneNames.Count] = boneCounts.GetValueOrDefault( mesh.BoneNames.Count ) + 1;
			var tree = Cr2wReader.ReadChunk( mesh.File, mesh.File.Chunks[0], out _ );
			var packed = tree.Get<Cr2wArray>( "chunks" )!.Items.Cast<Cr2wStruct>().ToList();
			// Position-only shadow entries may follow the packed chunks; there are never fewer entries than packed chunks.
			if ( packed.Count > mesh.Chunks.Count ) Problem( "fewer entries than packed chunks", path );

			foreach ( var p in packed )
			{
				var vt = p.Get( "vertexType" ) is Cr2wScalar v ? v.Text ?? v.Integer.ToString() : "(default)";
				vertexTypes[vt] = vertexTypes.GetValueOrDefault( vt ) + 1;
				var nb = p.Get( "numBonesPerVertex" ) is Cr2wScalar b ? b.Integer.ToString() : "(default)";
				bonesPerVertex[nb] = bonesPerVertex.GetValueOrDefault( nb ) + 1;
			}

			bool boundsFlagged = false, bindFlagged = false, noBoneList = false;
			byte[] buffer;
			try { buffer = index.Read( mesh.BufferPath( path )! ); }
			catch ( Exception ex ) { Problem( "buffer: " + ex.Message.Split( ':' )[0], path ); continue; }
			if ( buffer.Length != mesh.IndexBufferOffset + mesh.IndexBufferSize ) Problem( "buffer size differs from the table", path );

			var lodBoxes = new Dictionary<int, (System.Numerics.Vector3 low, System.Numerics.Vector3 high)>();
			for ( var i = 0; i < mesh.Chunks.Count; i++ )
			{
				var c = mesh.Chunks[i];
				chunksChecked++;
				if ( c.IsShadowOnly ) shadow++;
				if ( i < packed.Count )
				{
					long Get( string n ) => packed[i].Get( n ) is Cr2wScalar s ? s.Integer : 0;
					if ( Get( "numVertices" ) != c.VertexCount ) Problem( "vertex count differs from packed table", path );
					if ( Get( "numIndices" ) != c.IndexCount ) Problem( "index count differs from packed table", path );
					if ( Get( "materialID" ) != c.MaterialId ) Problem( "material id differs from packed table", path );
					// A chunk may reuse another chunk's indices (the offset then differs from firstIndex * 2), so only the range is checked.
					if ( Get( "firstIndex" ) * 2 != c.IndexByteOffset ) sharedIndices++;
				}

				if ( c.IndexByteOffset + 2 * c.IndexCount > mesh.IndexBufferSize ) Problem( "indices outside the index buffer", path );

				if ( c.IndexCount % 3 != 0 ) Problem( "index count not a multiple of 3", path );
				if ( c.IsShadowOnly || c.VertexCount == 0 ) continue;
				// Each stream starts on a 16-byte boundary, so the gap after a stream is its size plus 0-15 bytes of padding.
				var o = c.StreamOffsets;
				var stride = c.IsSkinned ? 16 : 8;
				var kind = c.IsSkinned ? "skinned" : "plain";
				// Chunks can share a stream with another chunk (the beards share UVs and the fourth stream between variants), so spacing is only checked where the streams ascend.
				if ( o[1] > o[0] && (o[1] - o[0] < stride * c.VertexCount || o[1] - o[0] >= stride * c.VertexCount + 16) ) Problem( $"{kind} position stream is not {stride} bytes per vertex", path );
				if ( o[2] > o[1] && (o[2] - o[1] < 4 * c.VertexCount || o[2] - o[1] >= 4 * c.VertexCount + 16) ) Problem( "uv stream is not 4 bytes per vertex", path );
				if ( o[3] > o[2] && (o[3] - o[2] < 8 * c.VertexCount || o[3] - o[2] >= 8 * c.VertexCount + 16) ) Problem( "normal stream is not 8 bytes per vertex", path );
				if ( o[0] + stride * c.VertexCount > mesh.VertexBufferSize ) Problem( "position stream outside the vertex buffer", path );
				if ( o[1] + 4 * c.VertexCount > mesh.VertexBufferSize ) Problem( "uv stream outside the vertex buffer", path );
				if ( o[3] != 0 ) sharedFourth++;
				if ( o[3] != 0 && o[3] + 8 * c.VertexCount > mesh.VertexBufferSize ) Problem( "stream 3 outside the vertex buffer", path );
				if ( o[2] + 8 * c.VertexCount > mesh.VertexBufferSize ) Problem( "normal stream outside the vertex buffer", path );
				formats[kind] = formats.GetValueOrDefault( kind ) + 1;

				MeshGeometry g;
				try { g = mesh.Decode( c, buffer ); }
				catch ( Exception ex ) { Problem( "decode: " + ex.Message.Split( ':' )[0], path ); continue; }
				vertices += g.Positions.Length;
				if ( g.Positions.Length > 0 )
				{
					var low = g.Positions.Aggregate( System.Numerics.Vector3.Min );
					var high = g.Positions.Aggregate( System.Numerics.Vector3.Max );
					for ( var lod = 0; lod < 8; lod++ )
						if ( (c.LodMask & (1 << lod)) != 0 )
							lodBoxes[lod] = lodBoxes.TryGetValue( lod, out var box ) ? (System.Numerics.Vector3.Min( box.low, low ), System.Numerics.Vector3.Max( box.high, high )) : (low, high);
				}

				if ( g.Indices.Any( x => x >= c.VertexCount ) ) Problem( "index beyond vertex count", path );
				if ( g.Indices.Length == 0 ) Problem( "chunk without indices", path );

				for ( var k = 0; k < g.Positions.Length; k++ )
				{
					var pos = g.Positions[k];
					var outside = Math.Max( Math.Max( mesh.BoundsMin.X - pos.X, pos.X - mesh.BoundsMax.X ), Math.Max( Math.Max( mesh.BoundsMin.Y - pos.Y, pos.Y - mesh.BoundsMax.Y ), Math.Max( mesh.BoundsMin.Z - pos.Z, pos.Z - mesh.BoundsMax.Z ) ) );
					worstBounds = Math.Max( worstBounds, outside );
					if ( outside > 0.05f && !boundsFlagged ) { boundsFlagged = true; Problem( "position more than 5 cm outside the bounding box", path ); }
					if ( g.BoneIndices is null || g.BoneWeights is null )
						continue;

					for ( var s = 0; s < 4; s++ )
					{
						var id = g.BoneIndices[k * 4 + s];
						var w = g.BoneWeights[k * 4 + s];
						if ( mesh.BoneNames.Count == 0 ) { if ( !noBoneList ) { noBoneList = true; noBoneMeshes++; } break; }
						if ( w > 0 && id >= mesh.BoneNames.Count ) { Problem( "bone id beyond the bone list", path ); break; }
					}

					var raw = Enumerable.Range( 12, 4 ).Sum( q => buffer[c.StreamOffsets[0] + k * 16 + q] );
					weightSumMin = Math.Min( weightSumMin, raw );
					worstWeightSum = Math.Max( worstWeightSum, raw );
				}
			}

			// Each declared LOD should be a whole copy of the mesh: it needs chunks, and its bounding box should match LOD 0's.
			var declared = Math.Max( 1, mesh.LodDistances.Count );
			var real = mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ).ToList();
			if ( real.Any( c => c.LodMask >> declared != 0 ) ) Problem( "LOD mask bit beyond the declared LODs", path );
			for ( var lod = 0; lod < declared; lod++ )
				if ( !lodBoxes.ContainsKey( lod ) ) { Problem( "a declared LOD has no chunks", path ); break; }

			if ( lodBoxes.TryGetValue( 0, out var zero ) )
			{
				var size = ( zero.high - zero.low ).Length();
				foreach ( var (lod, box) in lodBoxes )
					if ( lod > 0 && ( ( box.low - zero.low ).Length() > 0.1f * size || ( box.high - zero.high ).Length() > 0.1f * size ) ) { Problem( "a LOD's bounding box differs from LOD 0's by more than 10%", path ); break; }
			}

			var pattern = $"{declared} declared LODs, masks {string.Join( ",", real.Select( c => c.LodMask ).Distinct().OrderBy( x => x ) )}";
			lodPatterns[pattern] = lodPatterns.GetValueOrDefault( pattern ) + 1;

			// Inverse bind must send each bone's bind position to the origin of that bone.
			for ( var b = 0; b < mesh.BoneNames.Count; b++ )
			{
				var q = System.Numerics.Vector3.Transform( mesh.BonePositions[b], mesh.InverseBind[b] );
				worstBind = Math.Max( worstBind, q.Length() );
				if ( q.Length() > 0.02f && !bindFlagged ) { bindFlagged = true; Problem( "inverse bind sends a bone position more than 2 cm from the origin", path ); }
			}

			// Repeated names are fine if they carry the same inverse bind (then either entry can stand in for the other).
			foreach ( var group in mesh.BoneNames.Select( ( name, i ) => (name, i) ).GroupBy( x => x.name ).Where( x => x.Count() > 1 ) )
			{
				var first = mesh.InverseBind[group.First().i];
				if ( group.Skip( 1 ).Any( x => mesh.InverseBind[x.i] != first ) ) { Problem( "duplicate bone names with different inverse binds", path ); if ( problems["duplicate bone names with different inverse binds"] <= 3 ) Console.WriteLine( $"  {path}: {group.Key} at bones {string.Join( ",", group.Select( x => x.i ) )}" ); }
			}

			var duplicates = mesh.BoneNames.GroupBy( x => x ).Where( x => x.Count() > 1 ).Select( x => x.Key ).ToList();
			if ( duplicates.Count > 0 )
			{
				Problem( "duplicate bone names", path );
				if ( problems["duplicate bone names"] <= 3 ) Console.WriteLine( $"  duplicate names in {path}: {string.Join( ",", duplicates )}" );
			}
		}

		Console.WriteLine( $"{skinned} skinned meshes, {chunksChecked} chunks ({shadow} shadow-only), {vertices} vertices in {sw.Elapsed.TotalSeconds:F0}s" );
		Console.WriteLine( $"  chunk formats by entry byte 21: {string.Join( ", ", formats.Select( x => $"{x.Key}={x.Value}" ) )}; {sharedIndices} chunks reuse other indices, {sharedFourth} have a fourth stream; {noBoneMeshes} meshes have skinned chunks but no bone list" );
		foreach ( var (k, n) in lodPatterns.OrderByDescending( x => x.Value ).Take( 12 ) ) Console.WriteLine( $"  {n,6}  {k}" );
		Console.WriteLine( $"  vertexType:{string.Join( ", ", vertexTypes.Select( x => $"{x.Key}={x.Value}" ) )}" );
		Console.WriteLine( $"  numBonesPerVertex: {string.Join( ", ", bonesPerVertex.Select( x => $"{x.Key}={x.Value}" ) )}" );
		Console.WriteLine( $"  bone counts: min {boneCounts.Keys.Min()} max {boneCounts.Keys.Max()}" );
		Console.WriteLine( $"  worst inverse-bind residual {worstBind:F5} m; worst position outside the bounding box {worstBounds:F5} m; raw weight sum {weightSumMin}..{worstWeightSum}" );
		foreach ( var (k, n) in problems.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,7}  {k}   e.g. {examples[k]}" );
		return problems.Count == 0 ? 0 : 1;
	}

	// Tw3.Tool graph-props: tally the scalar properties (bools and enums) of every CMaterialGraph's top-level chunk, with their values
	public static int GraphProps()
	{
		using var index = BundleIndex.Open( Bundles );
		var tally = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		var graphs = 0;
		var chunkTypes = new Dictionary<string, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
			if ( chunk is null ) continue;
			graphs++;
			foreach ( var c in file.Chunks )
				chunkTypes[c.TypeName] = chunkTypes.GetValueOrDefault( c.TypeName ) + 1;
			var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
			foreach ( var field in tree.Fields )
			{
				if ( field.Value is not Cr2wScalar s || field.TypeName.StartsWith( "handle" ) || field.TypeName == "CName" ) continue;
				var key = $"{field.Name}:{field.TypeName}={(s.Text ?? s.Integer.ToString())}";
				tally[key] = tally.GetValueOrDefault( key ) + 1;
				examples.TryAdd( key, path );
			}
		}

		Console.WriteLine( $"{graphs} graphs; chunk types in them: {string.Join( ", ", chunkTypes.OrderByDescending( x => x.Value ).Select( x => $"{x.Key}={x.Value}" ) )}" );
		foreach ( var (k, n) in tally.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {n,5}  {k}   e.g. {examples[k]}" );
		return 0;
	}

	// Tw3.Tool blend-instances: for mesh material instances whose base is a blended graph, what their parameters look like (texture or parameters only, and the opacity-like values)
	public static int BlendInstances()
	{
		using var index = BundleIndex.Open( Bundles );
		var modes = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
				if ( chunk is null ) continue;
				if ( Cr2wReader.ReadChunk( file, chunk, out _ ).Get( "blendMode" ) is Cr2wScalar { Text: { } mode } ) modes[path] = mode;
			}
			catch { }
		}

		var stats = new Dictionary<string, int>();
		var values = new Dictionary<string, List<double>>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				if ( file.Chunks[i].TypeName != "CMaterialInstance" ) continue;
				var tree = Cr2wReader.ReadChunk( file, file.Chunks[i], out var end );
				if ( tree.Get( "baseMaterial" ) is not Cr2wScalar { Integer: < 0 } b ) continue;
				if ( !modes.TryGetValue( BundleIndex.NormalizePath( file.Imports[(int)-b.Integer - 1].Path ), out var mode ) ) continue;

				var parameters = file.ReadParameters( file.Chunks[i], end );
				var hasDiffuse = parameters.Any( p => p.Name is "Diffuse" or "diffuse" or "dif" or "Sampler1" && p.Value is Cr2wScalar { Integer: < 0 } );
				var key = $"{mode}: {(hasDiffuse ? "has a diffuse-like texture" : "no diffuse texture")}";
				stats[key] = stats.GetValueOrDefault( key ) + 1;
				foreach ( var p in parameters.Where( p => p.TypeName == "Float" && p.Value is Cr2wScalar && ( p.Name.Contains( "alpha", StringComparison.OrdinalIgnoreCase ) || p.Name.Contains( "transpar", StringComparison.OrdinalIgnoreCase ) || p.Name.Contains( "opac", StringComparison.OrdinalIgnoreCase ) ) ) )
				{
					var vk = $"{mode} {p.Name}";
					if ( !values.TryGetValue( vk, out var list ) ) values[vk] = list = new List<double>();
					list.Add( ((Cr2wScalar)p.Value).Real );
				}
			}
		}

		foreach ( var (k, n) in stats.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {n,6}  {k}" );
		Console.WriteLine( "opacity-like float parameters set on instances (count; min / median / max):" );
		foreach ( var (k, list) in values.OrderByDescending( x => x.Value.Count ).Take( 16 ) )
		{
			var s = list.OrderBy( x => x ).ToList();
			Console.WriteLine( $"  {k}: {s.Count}; {s[0]:G3} / {s[s.Count / 2]:G3} / {s[^1]:G3}" );
		}

		return 0;
	}

	// Tw3.Tool blend-params: for graphs with each blend mode, how many declare each scalar/color/texture parameter (names that may carry opacity)
	public static int BlendParams()
	{
		using var index = BundleIndex.Open( Bundles );
		var byMode = new Dictionary<string, Dictionary<string, int>>();
		var graphsPerMode = new Dictionary<string, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
			if ( chunk is null ) continue;
			var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
			var mode = (tree.Get( "blendMode" ) as Cr2wScalar)?.Text ?? "RBM_None (opaque)";
			graphsPerMode[mode] = graphsPerMode.GetValueOrDefault( mode ) + 1;
			if ( !byMode.TryGetValue( mode, out var names ) ) byMode[mode] = names = new Dictionary<string, int>();
			foreach ( var c in file.Chunks.Where( c => c.TypeName.StartsWith( "CMaterialParameter" ) ) )
			{
				var p = Cr2wReader.ReadChunk( file, c, out _ );
				if ( p.Get( "parameterName" ) is Cr2wScalar { Text: { } name } ) names[$"{name} ({c.TypeName["CMaterialParameter".Length..]})"] = names.GetValueOrDefault( $"{name} ({c.TypeName["CMaterialParameter".Length..]})" ) + 1;
			}
		}

		foreach ( var (mode, names) in byMode )
		{
			Console.WriteLine( $"{mode}: {graphsPerMode[mode]} graphs" );
			Console.WriteLine( "  " + string.Join( ", ", names.OrderByDescending( x => x.Value ).Take( mode.StartsWith( "RBM_None" ) ? 12 : 40 ).Select( x => $"{x.Key} x{x.Value}" ) ) );
		}

		return 0;
	}

	// Tw3.Tool blend-meshes: meshes whose imported material graphs are alpha blended or additive, with a few examples of each
	public static int BlendMeshes()
	{
		using var index = BundleIndex.Open( Bundles );
		var modes = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				var chunk = file.Chunks.FirstOrDefault( c => c.TypeName == "CMaterialGraph" );
				if ( chunk is null ) continue;
				var tree = Cr2wReader.ReadChunk( file, chunk, out _ );
				if ( tree.Get( "blendMode" ) is Cr2wScalar { Text: { } mode } ) modes[path] = mode;
			}
			catch { }
		}

		var counts = new Dictionary<string, int>();
		var examples = new Dictionary<string, List<string>>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Cr2wFile file;
			try { file = Cr2wFile.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			foreach ( var mode in file.Imports.Select( i => modes.GetValueOrDefault( BundleIndex.NormalizePath( i.Path ) ) ).Where( m => m is not null ).Distinct() )
			{
				counts[mode!] = counts.GetValueOrDefault( mode! ) + 1;
				if ( !examples.TryGetValue( mode!, out var list ) ) examples[mode!] = list = new List<string>();
				if ( list.Count < 6 && !path.Contains( "/fx/" ) || list.Count < 3 ) list.Add( path );
			}
		}

		Console.WriteLine( $"{modes.Count} graphs with a blend mode" );
		foreach ( var (mode, n) in counts ) Console.WriteLine( $"  {mode}: {n} meshes reference such a graph\n    " + string.Join( "\n    ", examples[mode] ) );
		return 0;
	}

	// Tw3.Tool chunk-overlap <path> <chunkA> <chunkB>: how close chunk B's vertices lie to chunk A's surface (nearest point on A's triangles), signed along A's normal
	public static int ChunkOverlap( string path, int a, int b )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		var ga = mesh.Decode( mesh.Chunks[a], buffer );
		var gb = mesh.Decode( mesh.Chunks[b], buffer );
		Console.WriteLine( $"A: chunk {a} material {mesh.Chunks[a].MaterialId}, {ga.Positions.Length} vertices, {ga.Indices.Length / 3} triangles; B: chunk {b} material {mesh.Chunks[b].MaterialId}, {gb.Positions.Length} vertices, {gb.Indices.Length / 3} triangles" );

		var distances = new List<float>();
		var signed = new List<float>();
		var normalDots = new List<float>();
		for ( var i = 0; i < gb.Positions.Length; i++ )
		{
			var p = gb.Positions[i];
			var best = float.MaxValue;
			var bestSigned = 0f;
			var bestNormal = System.Numerics.Vector3.Zero;
			for ( var t = 0; t + 2 < ga.Indices.Length; t += 3 )
			{
				var v0 = ga.Positions[ga.Indices[t]];
				var v1 = ga.Positions[ga.Indices[t + 1]];
				var v2 = ga.Positions[ga.Indices[t + 2]];
				var q = ClosestOnTriangle( p, v0, v1, v2 );
				var d = ( p - q ).Length();
				if ( d < best )
				{
					best = d;
					var n = System.Numerics.Vector3.Normalize( System.Numerics.Vector3.Cross( v1 - v0, v2 - v0 ) );
					// Winding is clockwise seen from the front, so the geometric normal points inward; flip it to the stored-normal side.
					var stored = ga.Normals[ga.Indices[t]] + ga.Normals[ga.Indices[t + 1]] + ga.Normals[ga.Indices[t + 2]];
					if ( System.Numerics.Vector3.Dot( n, stored ) < 0 ) n = -n;
					bestSigned = System.Numerics.Vector3.Dot( p - q, n );
					bestNormal = n;
				}
			}

			distances.Add( best );
			signed.Add( bestSigned );
			normalDots.Add( System.Numerics.Vector3.Dot( gb.Normals[i], bestNormal ) );
		}

		static string Stats( List<float> v ) { var s = v.OrderBy( x => x ).ToList(); return $"min {s[0] * 1000:F2} mm, median {s[s.Count / 2] * 1000:F2} mm, 90% {s[s.Count * 9 / 10] * 1000:F2} mm, max {s[^1] * 1000:F2} mm"; }
		Console.WriteLine( $"  distance of B's vertices to A's surface: {Stats( distances )}" );
		Console.WriteLine( $"  signed offset along A's outward normal:  {Stats( signed )}" );
		Console.WriteLine( $"  B vertices within 1 mm of A: {distances.Count( d => d < 0.001f )}, within 5 mm: {distances.Count( d => d < 0.005f )}, within 2 cm: {distances.Count( d => d < 0.02f )} of {distances.Count}" );
		Console.WriteLine( $"  B normal vs A normal at the closest point: mean dot {normalDots.Average():F3}; {normalDots.Count( d => d > 0.9f )} above 0.9, {normalDots.Count( d => d < 0 )} negative" );

		Console.WriteLine( $"  bounds A: {ga.Positions.Aggregate( System.Numerics.Vector3.Min )}..{ga.Positions.Aggregate( System.Numerics.Vector3.Max )}" );
		Console.WriteLine( $"  bounds B: {gb.Positions.Aggregate( System.Numerics.Vector3.Min )}..{gb.Positions.Aggregate( System.Numerics.Vector3.Max )}" );
		var uvA = ga.Uvs;
		var uvB = gb.Uvs;
		{ var cov = TriCoverage( ga, gb ); var rev = TriCoverage( gb, ga ); Console.WriteLine( $"  B triangles whose centroid lies within 1 mm of A: {cov} of {gb.Indices.Length / 3}; A triangles within 1 mm of B: {rev} of {ga.Indices.Length / 3}" ); }
		Console.WriteLine( $"  UV range A: u {uvA.Min( u => u.X ):F3}..{uvA.Max( u => u.X ):F3} v {uvA.Min( u => u.Y ):F3}..{uvA.Max( u => u.Y ):F3}; B: u {uvB.Min( u => u.X ):F3}..{uvB.Max( u => u.X ):F3} v {uvB.Min( u => u.Y ):F3}..{uvB.Max( u => u.Y ):F3}" );
		return 0;
	}

	/// <summary>How many of <paramref name="from"/>'s triangles have their centroid within 1 mm of <paramref name="onto"/>'s surface.</summary>
	static int TriCoverage( MeshGeometry onto, MeshGeometry from )
	{
		var count = 0;
		for ( var t = 0; t + 2 < from.Indices.Length; t += 3 )
		{
			var centroid = ( from.Positions[from.Indices[t]] + from.Positions[from.Indices[t + 1]] + from.Positions[from.Indices[t + 2]] ) / 3;
			var best = float.MaxValue;
			for ( var u = 0; u + 2 < onto.Indices.Length && best >= 0.001f; u += 3 )
				best = Math.Min( best, ( centroid - ClosestOnTriangle( centroid, onto.Positions[onto.Indices[u]], onto.Positions[onto.Indices[u + 1]], onto.Positions[onto.Indices[u + 2]] ) ).Length() );
			if ( best < 0.001f ) count++;
		}

		return count;
	}

	static System.Numerics.Vector3 ClosestOnTriangle( System.Numerics.Vector3 p, System.Numerics.Vector3 a, System.Numerics.Vector3 b, System.Numerics.Vector3 c )
	{
		// Ericson, Real-Time Collision Detection, closest point on a triangle
		var ab = b - a; var ac = c - a; var ap = p - a;
		var d1 = System.Numerics.Vector3.Dot( ab, ap ); var d2 = System.Numerics.Vector3.Dot( ac, ap );
		if ( d1 <= 0 && d2 <= 0 ) return a;
		var bp = p - b;
		var d3 = System.Numerics.Vector3.Dot( ab, bp ); var d4 = System.Numerics.Vector3.Dot( ac, bp );
		if ( d3 >= 0 && d4 <= d3 ) return b;
		var vc = d1 * d4 - d3 * d2;
		if ( vc <= 0 && d1 >= 0 && d3 <= 0 ) return a + ab * ( d1 / ( d1 - d3 ) );
		var cp = p - c;
		var d5 = System.Numerics.Vector3.Dot( ab, cp ); var d6 = System.Numerics.Vector3.Dot( ac, cp );
		if ( d6 >= 0 && d5 <= d6 ) return c;
		var vb = d5 * d2 - d1 * d6;
		if ( vb <= 0 && d2 >= 0 && d6 <= 0 ) return a + ac * ( d2 / ( d2 - d6 ) );
		var va = d3 * d6 - d5 * d4;
		if ( va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0 ) return b + ( c - b ) * ( ( d4 - d3 ) / ( ( d4 - d3 ) + ( d5 - d6 ) ) );
		var denom = 1 / ( va + vb + vc );
		return a + ab * ( vb * denom ) + ac * ( vc * denom );
	}

	// Tw3.Tool lod-info <path>: per LOD, how many chunks, vertices and triangles carry its mask bit, and which materials they use
	public static int LodInfo( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		Console.WriteLine( $"lod distances (m): [{string.Join( ", ", mesh.LodDistances )}]; {mesh.Chunks.Count} chunks" );
		for ( var lod = 0; lod < 8; lod++ )
		{
			var chunks = mesh.Chunks.Where( c => !c.IsShadowOnly && (c.LodMask & (1 << lod)) != 0 ).ToList();
			if ( chunks.Count == 0 ) continue;
			Console.WriteLine( $"  LOD{lod}: {chunks.Count} chunks, {chunks.Sum( c => c.VertexCount )} vertices, {chunks.Sum( c => c.IndexCount ) / 3} triangles, materials {string.Join( ",", chunks.Select( c => c.MaterialId ).Distinct().OrderBy( x => x ) )}" );
		}

		foreach ( var c in mesh.Chunks.Where( c => c.IsShadowOnly ) ) Console.WriteLine( $"  position-only: mask {c.LodMask:X} material {c.MaterialId} vertices {c.VertexCount} triangles {c.IndexCount / 3} flags {c.Flags:X4}" );
		Console.WriteLine( $"  masks in file: {string.Join( ", ", mesh.Chunks.GroupBy( c => c.LodMask ).OrderBy( g => g.Key ).Select( g => $"{g.Key:X}x{g.Count()}" ) )}; position-only entries: {mesh.Chunks.Count( c => c.IsShadowOnly )}" );
		return 0;
	}

	// Tw3.Tool skin-probe <path>
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( path ) );
		var mesh = Cr2wReader.ReadChunk( file, file.Chunks[0], out var end );
		var chunkEnd = file.Chunks[0].DataOffset + file.Chunks[0].DataSize;
		Console.WriteLine( $"trailer {end}..{chunkEnd} ({chunkEnd - end} bytes): {Convert.ToHexString( file.Data.AsSpan( end, chunkEnd - end ) )}" );
		try
		{
			var parsed = W2Mesh.Parse( file.Data );
			Console.WriteLine( $"W2Mesh: {parsed.BoneNames.Count} bones: {string.Join( ",", parsed.BoneNames.Take( 12 ) )}" );
			var buf = index.Read( parsed.BufferPath( path )! );
			foreach ( var c in parsed.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ) )
			{
				var g = parsed.Decode( c, buf );
				Console.WriteLine( $"  chunk nv={c.VertexCount}: max bone id {g.BoneIndices!.Max()}; first ids {string.Join( " ", g.BoneIndices!.Take( 16 ) )}; w {string.Join( " ", g.BoneWeights!.Take( 8 ).Select( w => w.ToString( "F2" ) ) )}" );
			}
		}
		catch ( Exception ex ) { Console.WriteLine( "W2Mesh.Parse: " + ex.Message ); }

		Console.WriteLine( $"internalVersion {(mesh.Get( "internalVersion" ) as Cr2wScalar)?.Integer.ToString() ?? "(default)"}; bonePositions {mesh.Get<Cr2wStruct>( "cookedData" )?.Get<Cr2wArray>( "bonePositions" )?.Items.Count}" );
		var cooked = mesh.Get<Cr2wStruct>( "cookedData" )!;
		var items = cooked.Get<Cr2wArray>( "renderChunks" )!.Items;
		var bytes = items.Select( i => (byte)((Cr2wScalar)i).Integer ).ToArray();
		Console.WriteLine( $"renderChunks {bytes.Length} bytes: {Convert.ToHexString( bytes )}" );

		var packed = mesh.Get<Cr2wArray>( "chunks" )!.Items.Cast<Cr2wStruct>().ToList();
		foreach ( var c in packed )
			Console.WriteLine( $"  packed: {string.Join( ", ", new[] { "vertexType", "numBonesPerVertex", "materialID", "numVertices", "numIndices", "firstVertex", "firstIndex" }.Select( n => $"{n}={(c.Get( n ) is Cr2wScalar s ? (s.Text ?? s.Integer.ToString()) : "-")}" ) )}" );

		var rb = (int)((Cr2wScalar)cooked.Get( "renderBuffer" )!).Integer;
		var bufferPath = $"{path}.{file.Buffers[rb - 1].Index}.buffer";
		var buffer = index.Read( bufferPath );
		Console.WriteLine( $"buffer {bufferPath}: {buffer.Length} bytes" );

		var count = bytes[0];
		for ( var i = 0; i < count; i++ )
		{
			var e = bytes.AsSpan( 1 + i * 37, 37 ).ToArray();
			Console.WriteLine( $"entry {i}: {Convert.ToHexString( e )}" );
			var offs = new[] { 1, 5, 9, 13 }.Select( o => (int)BitConverter.ToUInt32( e, o ) ).ToArray();
			var nv = packed[i].Get( "numVertices" ) is Cr2wScalar v ? (int)v.Integer : 0;
			for ( var s = 0; s < offs.Length; s++ )
			{
				var next = s + 1 < offs.Length ? offs[s + 1] : -1;
				var stride = next > 0 && nv > 0 ? (next - offs[s]) / (double)nv : double.NaN;
				Console.WriteLine( $"  stream {s} @{offs[s]} stride~{stride:F2}: {Convert.ToHexString( buffer.AsSpan( offs[s], Math.Min( 48, buffer.Length - offs[s] ) ) )}" );
			}
		}

		return 0;
	}
}
