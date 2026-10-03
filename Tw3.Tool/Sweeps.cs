using System.Diagnostics;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Whole-install sweeps over CR2W resources (phase 4).</summary>
static class Sweeps
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static readonly Dictionary<string, string> RawExamples = new();
	static string CurrentPath = "";
	static Cr2wFile? CurrentFile;
	static void Bump( Dictionary<string, int> d, string key ) => d[key] = d.GetValueOrDefault( key ) + 1;

	static void CollectRaw( Cr2wValue v, string where, Dictionary<string, int> raw )
	{
		switch ( v )
		{
			case Cr2wStruct s:
				foreach ( var f in s.Fields )
				{
					if ( f.Value is Cr2wRaw r )
					{
						var key = $"{where}.{f.Name} : {r.TypeName}";
						Bump( raw, key );
						if ( RawExamples.Count( x => x.Key.StartsWith( r.TypeName + "#" ) ) < 5 )
							RawExamples.TryAdd( r.TypeName + "#" + RawExamples.Count( x => x.Key.StartsWith( r.TypeName + "#" ) ), string.Join( " ", r.Bytes.Take( 40 ).Select( b => $"{b:X2}" ) ) + $"  ({r.Bytes.Length}B in {key}) file={CurrentPath} names[0x15]={CurrentFile!.Names[Math.Min( 0x15, CurrentFile.Names.Count - 1 )]}" );
					}
					else CollectRaw( f.Value, $"{where}.{f.Name}", raw );
				}
				break;
			case Cr2wArray a:
				foreach ( var item in a.Items.Take( 1 ) ) CollectRaw( item, where + "[]", raw );
				break;
		}
	}

	// Tw3.Tool cr2w-sweep <ext> - parses every file of the extension, reports failures and undecoded (raw) property types
	public static int Cr2w( string ext )
	{
		using var index = BundleIndex.Open( Bundles );
		var files = index.Files.Where( f => f.Key.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ).ToList();
		Console.WriteLine( $"{files.Count} {ext} files" );

		int ok = 0, bad = 0, chunkCount = 0;
		var failures = new Dictionary<string, int>();
		var raw = new Dictionary<string, int>();
		var chunkTypes = new Dictionary<string, int>();
		var watch = Stopwatch.StartNew();

		foreach ( var (path, entry) in files )
		{
			try
			{
				var data = entry.Bundle.Read( entry );
				var f = Cr2wFile.Parse( data );
				CurrentPath = path; CurrentFile = f;
				foreach ( var c in f.Chunks )
				{
					chunkCount++;
					Bump( chunkTypes, c.TypeName );
					var tree = Cr2wReader.ReadChunk( f, c, out _ );
					CollectRaw( tree, c.TypeName, raw );
				}
				ok++;
			}
			catch ( Exception ex )
			{
				bad++;
				var k = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
				Bump( failures, k );
				if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" );
			}
		}

		Console.WriteLine( $"parsed {ok}, failed {bad}, {chunkCount} chunks in {watch.Elapsed.TotalSeconds:F0}s" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 15 ) ) Console.WriteLine( $"  fail {n,7}  {k}" );
		Console.WriteLine( "chunk types:" );
		foreach ( var (k, n) in chunkTypes.OrderByDescending( x => x.Value ).Take( 25 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "examples per raw type:" );
		foreach ( var (t, h) in RawExamples.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {t}: {h}" );
		Console.WriteLine( "undecoded (raw) property types, one count per file-chunk occurrence:" );
		foreach ( var (k, n) in raw.OrderByDescending( x => x.Value ).Take( 40 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		return bad == 0 ? 0 : 1;
	}

	// Tw3.Tool mesh-sweep - parses every .w2mesh, loads its buffer and checks the geometry for consistency
	public static int Mesh( int limit )
	{
		using var index = BundleIndex.Open( Bundles );
		var files = index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ).Take( limit ).ToList();
		Console.WriteLine( $"{files.Count} .w2mesh files" );

		int ok = 0;
		var problems = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		int chunksChecked = 0, lodChunks = 0, shadowChunks = 0;
		long repairedVerts = 0, windingAgree = 0, windingDisagree = 0;
		var lodCounts = new Dictionary<string, int>();
		var watch = Stopwatch.StartNew();

		void Problem( string kind, string path )
		{
			Bump( problems, kind );
			examples.TryAdd( kind, path );
		}

		foreach ( var (path, entry) in files )
		{
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); }
			catch ( NotSupportedException nse ) { var k = "(skipped: " + nse.Message + ")"; Bump( problems, k ); examples.TryAdd( k, path ); continue; }
			catch ( Exception ex ) { Problem( "parse: " + (ex.Message.Length > 60 ? ex.Message[..60] : ex.Message), path ); continue; }

			var bufPath = mesh.BufferPath( path );
			if ( bufPath is null ) { Problem( "no geometry buffer", path ); continue; }

			byte[] buffer;
			try { buffer = index.Read( bufPath ); }
			catch ( Exception ex ) { Problem( "buffer missing: " + ex.GetType().Name, path ); continue; }

			if ( buffer.Length != mesh.File.Buffers[mesh.GeometryBufferEntry].MemorySize ) Problem( "buffer size != table size", path );
			if ( mesh.IndexBufferOffset + mesh.IndexBufferSize > buffer.Length ) Problem( "index buffer past end", path );
			if ( mesh.Chunks.Count == 0 ) Problem( "no chunks", path );
			Bump( lodCounts, $"lodMasks={string.Join( "", mesh.Chunks.Where( c => !c.IsShadowOnly ).Select( c => c.LodMask ).Distinct().OrderBy( x => x ).Select( x => x.ToString( "X" ) ) )}" );
			if ( !mesh.Chunks.Any( c => !c.IsShadowOnly ) ) examples.TryAdd( "all-shadow", path );

			var clean = true;
			foreach ( var c in mesh.Chunks )
			{
				chunksChecked++;
				if ( c.IsShadowOnly ) shadowChunks++; else lodChunks++;

				try
				{
					var vEnd = c.StreamOffsets[0] + c.VertexCount * 8;
					if ( vEnd > mesh.VertexBufferSize ) { Problem( "position stream past vertex buffer", path ); clean = false; continue; }
					if ( !c.IsShadowOnly && (c.StreamOffsets[1] + c.VertexCount * 4 > mesh.VertexBufferSize || c.StreamOffsets[2] + c.VertexCount * 8 > mesh.VertexBufferSize) )
					{ Problem( "uv/normal stream past vertex buffer", path ); clean = false; continue; }
					if ( c.IndexByteOffset + c.IndexCount * 2 > mesh.IndexBufferSize ) { Problem( "indices past index buffer", path ); clean = false; continue; }
					if ( c.IndexCount % 3 != 0 ) Problem( "index count not multiple of 3", path );

					var g = mesh.Decode( c, buffer );
					if ( c.VertexCount == 0 ) { Bump( problems, "(info: empty chunk, nv=0)" ); examples.TryAdd( "(info: empty chunk, nv=0)", path ); if ( c.IndexCount != 0 ) Problem( "indices without vertices", path ); continue; }
					var maxIndex = g.Indices.Length == 0 ? 0 : g.Indices.Max();
					if ( maxIndex >= c.VertexCount ) { Problem( "index >= vertex count (chunk-relative)", path ); clean = false; }
					if ( !c.IsShadowOnly && c.MaterialId >= mesh.Materials.Count ) Problem( "materialID >= materials", path );
					foreach ( var p in g.Positions )
						if ( !float.IsFinite( p.X + p.Y + p.Z ) ) { Problem( "non-finite position", path ); clean = false; break; }
					if ( !c.IsShadowOnly )
					{
						if ( g.RepairedNormals > 0 ) { repairedVerts += g.RepairedNormals; Bump( problems, "(info: chunks with rebuilt normals)" ); examples.TryAdd( "(info: chunks with rebuilt normals)", path ); }
						else
						{
							// Winding: does cross(p1-p0, p2-p0) point the same way as the stored vertex normals?
							for ( var t = 0; t + 2 < g.Indices.Length; t += 3 )
							{
								int a = g.Indices[t], b = g.Indices[t + 1], cc = g.Indices[t + 2];
								var face = System.Numerics.Vector3.Cross( g.Positions[b] - g.Positions[a], g.Positions[cc] - g.Positions[a] );
								if ( face.LengthSquared() < 1e-14f ) continue;
								if ( System.Numerics.Vector3.Dot( face, g.Normals[a] + g.Normals[b] + g.Normals[cc] ) > 0 ) windingAgree++; else windingDisagree++;
							}
						}
					}
				}
				catch ( Exception ex ) { Problem( "decode: " + ex.GetType().Name, path ); clean = false; }
			}

			if ( clean ) ok++;
		}

		Console.WriteLine( $"clean {ok}/{files.Count}; {chunksChecked} chunks ({lodChunks} real, {shadowChunks} shadow-only) in {watch.Elapsed.TotalSeconds:F0}s" );
		Console.WriteLine( $"  rebuilt normals on {repairedVerts} vertices; winding: cross(p1-p0,p2-p0) agrees with stored normals on {windingAgree} triangles, disagrees on {windingDisagree}" );
		foreach ( var (k, n) in problems.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,7}  {k}   e.g. {examples[k]}" );
		if ( examples.TryGetValue( "all-shadow", out var allShadow ) ) Console.WriteLine( "  all-position-only example: " + allShadow );
		foreach ( var (k, n) in lodCounts.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"  {n,7}  {k}" );
		return 0;
	}
}

static class MeshInfo
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool mesh-info <path>: chunk table plus per-chunk normal statistics
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		Console.WriteLine( $"bounds {mesh.BoundsMin}..{mesh.BoundsMax} scale {mesh.QuantizationScale} offset {mesh.QuantizationOffset} lods [{string.Join( ",", mesh.LodDistances )}] vb={mesh.VertexBufferSize} ib@{mesh.IndexBufferOffset}+{mesh.IndexBufferSize} buf={buffer.Length}" );
		for ( var i = 0; i < mesh.Chunks.Count && i < 12; i++ )
		{
			var c = mesh.Chunks[i];
			var g = mesh.Decode( c, buffer );
			var bad = g.Normals.Count( n => MathF.Abs( n.Length() - 1 ) > 0.1f );
			if ( bad > 0 && !c.IsShadowOnly ) foreach ( var k in Enumerable.Range( 0, g.Normals.Length ).Where( k => MathF.Abs( g.Normals[k].Length() - 1 ) > 0.1f ).Take( 6 ) ) Console.WriteLine( $"    bad v{k}: n={g.Normals[k]} len={g.Normals[k].Length():F3} raw={BitConverter.ToUInt32( buffer, c.StreamOffsets[2] + k * 8 ):X8} {BitConverter.ToUInt32( buffer, c.StreamOffsets[2] + k * 8 + 4 ):X8}" );
			var zero = g.Normals.Count( n => n.LengthSquared() < 1e-6f );
			Console.WriteLine( $"{i}: lod={c.LodMask:X} shadow={c.IsShadowOnly} mat={c.MaterialId} nv={c.VertexCount} ni={c.IndexCount} streams=[{string.Join( ",", c.StreamOffsets )}] flags={c.Flags:X4} badNormals={bad} (zero {zero}) p0={(g.Positions.Length > 0 ? g.Positions[0] : default)} n0={(g.Normals.Length > 0 ? g.Normals[0] : default)}" );
		}
		return 0;
	}
}

static class MatSweep
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool mat-sweep <ext> - tallies material parameter names/types and base materials in every CMaterialInstance
	public static int Run( string ext )
	{
		using var index = BundleIndex.Open( Bundles );
		var names = new Dictionary<string, int>();
		var bases = new Dictionary<string, int>();
		var instanceProps = new Dictionary<string, int>();
		int files = 0, mats = 0, fail = 0;

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ext, StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			try
			{
				var f = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				for ( var i = 0; i < f.Chunks.Count; i++ )
				{
					if ( f.Chunks[i].TypeName != "CMaterialInstance" ) continue;
					mats++;
					var tree = Cr2wReader.ReadChunk( f, f.Chunks[i], out var end );
					foreach ( var field in tree.Fields )
					{
						var k = field.Value is Cr2wScalar { } sc && field.TypeName == "Bool" ? $"{field.Name}:{field.TypeName}={sc.Integer}" : $"{field.Name}:{field.TypeName}";
						instanceProps[k] = instanceProps.GetValueOrDefault( k ) + 1;
					}

					var b = tree.Get( "baseMaterial" ) is Cr2wScalar s ? (s.Integer < 0 ? f.Imports[(int)-s.Integer - 1].Path : s.Integer > 0 ? "(chunk)" : "(none)") : "(missing)";
					bases[b] = bases.GetValueOrDefault( b ) + 1;
					foreach ( var p in f.ReadParameters( f.Chunks[i], end ) )
					{
						var k = $"{p.Name} : {p.TypeName}";
						names[k] = names.GetValueOrDefault( k ) + 1;
					}
				}
			}
			catch ( Exception ex ) { if ( fail++ < 5 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}

		Console.WriteLine( $"{files} files, {mats} material instances, {fail} failures" );
		Console.WriteLine( "base materials:" );
		foreach ( var (k, n) in bases.OrderByDescending( x => x.Value ).Take( 25 ) ) Console.WriteLine( $"  {n,7}  {k}" );
		Console.WriteLine( "instance properties (not parameters):" );
		foreach ( var (k, n) in instanceProps.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,7}  {k}" );
		Console.WriteLine( "parameters:" );
		foreach ( var (k, n) in names.OrderByDescending( x => x.Value ).Take( 45 ) ) Console.WriteLine( $"  {n,7}  {k}" );
		return fail == 0 ? 0 : 1;
	}
}

/// <summary>Offline check of mesh geometry: a software render (three orthographic views) and an OBJ export.</summary>
static class MeshView
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static List<(System.Numerics.Vector3[] pos, System.Numerics.Vector3[] nrm, int[] idx, int mat)> Load( string path, out W2Mesh mesh )
	{
		using var index = BundleIndex.Open( Bundles );
		mesh = W2Mesh.Parse( index.Read( path ) );
		var buffer = index.Read( mesh.BufferPath( path )! );
		var real = mesh.Chunks.Where( c => !c.IsShadowOnly && c.VertexCount > 0 ).ToList();
		if ( real.Count == 0 ) real = mesh.Chunks.Where( c => c.VertexCount > 0 ).DistinctBy( c => (c.StreamOffsets[0], c.IndexByteOffset) ).ToList();
		var lod = Enumerable.Range( 0, 8 ).First( l => real.Any( c => (c.LodMask & (1 << l)) != 0 ) );
		var list = new List<(System.Numerics.Vector3[], System.Numerics.Vector3[], int[], int)>();
		foreach ( var c in real.Where( c => (c.LodMask & (1 << lod)) != 0 ) )
		{
			var g = mesh.Decode( c, buffer );
			list.Add( (g.Positions, g.Normals, g.Indices, c.MaterialId) );
		}
		return list;
	}

	// Tw3.Tool mesh-obj <path> <out.obj>
	public static int Obj( string path, string outPath )
	{
		var parts = Load( path, out _ );
		using var w = new StreamWriter( outPath );
		var baseIndex = 1;
		var n = 0;
		foreach ( var (pos, nrm, idx, mat) in parts )
		{
			w.WriteLine( $"o chunk{n++}_mat{mat}" );
			foreach ( var p in pos ) w.WriteLine( FormattableString.Invariant( $"v {p.X} {p.Y} {p.Z}" ) );
			foreach ( var nn in nrm ) w.WriteLine( FormattableString.Invariant( $"vn {nn.X} {nn.Y} {nn.Z}" ) );
			for ( var t = 0; t + 2 < idx.Length; t += 3 )
				w.WriteLine( $"f {idx[t] + baseIndex}//{idx[t] + baseIndex} {idx[t + 1] + baseIndex}//{idx[t + 1] + baseIndex} {idx[t + 2] + baseIndex}//{idx[t + 2] + baseIndex}" );
			baseIndex += pos.Length;
		}
		Console.WriteLine( $"wrote {outPath}: {parts.Count} chunks, {parts.Sum( p => p.pos.Length )} vertices" );
		return 0;
	}

	// Tw3.Tool mesh-png <path> <out.png> - front, side and top views, Lambert-shaded, z-buffered
	public static int Png( string path, string outPath )
	{
		var parts = Load( path, out var mesh );
		const int size = 360;
		var rgba = new byte[size * 3 * size * 4];
		for ( var i = 0; i < rgba.Length; i += 4 ) { rgba[i] = rgba[i + 1] = rgba[i + 2] = 40; rgba[i + 3] = 255; }

		var lo = mesh.BoundsMin;
		var hi = mesh.BoundsMax;
		var centre = (lo + hi) / 2;
		var radius = MathF.Max( 0.01f, (hi - lo).Length() / 2 );
		// view k: (right axis, up axis, depth axis (towards viewer)); front looks along +Y from -Y
		var views = new (Func<System.Numerics.Vector3, float> x, Func<System.Numerics.Vector3, float> y, Func<System.Numerics.Vector3, float> depth)[]
		{
			( v => v.X, v => v.Z, v => -v.Y ),
			( v => v.Y, v => v.Z, v => v.X ),
			( v => v.X, v => -v.Y, v => v.Z ),
		};
		var light = System.Numerics.Vector3.Normalize( new System.Numerics.Vector3( -0.4f, -0.7f, 0.6f ) );
		var palette = new[] { (200, 170, 140), (140, 180, 210), (170, 210, 150), (210, 150, 170), (200, 200, 120), (150, 150, 220), (220, 180, 90), (120, 200, 190) };

		for ( var view = 0; view < 3; view++ )
		{
			var (fx, fy, fd) = views[view];
			var zbuf = new float[size * size];
			Array.Fill( zbuf, float.NegativeInfinity );
			foreach ( var (pos, nrm, idx, mat) in parts )
			{
				var (cr, cg, cb) = palette[mat % palette.Length];
				for ( var t = 0; t + 2 < idx.Length; t += 3 )
				{
					var pts = new (float x, float y, float z)[3];
					for ( var k = 0; k < 3; k++ )
					{
						var p = pos[idx[t + k]] - centre;
						pts[k] = ((fx( p ) / radius * 0.5f + 0.5f) * (size - 1), (1 - (fy( p ) / radius * 0.5f + 0.5f)) * (size - 1), fd( p ));
					}

					var n = nrm[idx[t]] + nrm[idx[t + 1]] + nrm[idx[t + 2]];
					var shade = 0.25f + 0.75f * MathF.Max( 0, System.Numerics.Vector3.Dot( System.Numerics.Vector3.Normalize( n ), light ) );

					var minX = (int)MathF.Max( 0, MathF.Floor( MathF.Min( pts[0].x, MathF.Min( pts[1].x, pts[2].x ) ) ) );
					var maxX = (int)MathF.Min( size - 1, MathF.Ceiling( MathF.Max( pts[0].x, MathF.Max( pts[1].x, pts[2].x ) ) ) );
					var minY = (int)MathF.Max( 0, MathF.Floor( MathF.Min( pts[0].y, MathF.Min( pts[1].y, pts[2].y ) ) ) );
					var maxY = (int)MathF.Min( size - 1, MathF.Ceiling( MathF.Max( pts[0].y, MathF.Max( pts[1].y, pts[2].y ) ) ) );
					var area = (pts[1].x - pts[0].x) * (pts[2].y - pts[0].y) - (pts[2].x - pts[0].x) * (pts[1].y - pts[0].y);
					if ( MathF.Abs( area ) < 1e-6f ) continue;

					for ( var py = minY; py <= maxY; py++ )
					for ( var px = minX; px <= maxX; px++ )
					{
						float w0 = ((pts[1].x - px) * (pts[2].y - py) - (pts[2].x - px) * (pts[1].y - py)) / area;
						float w1 = ((pts[2].x - px) * (pts[0].y - py) - (pts[0].x - px) * (pts[2].y - py)) / area;
						float w2 = 1 - w0 - w1;
						if ( w0 < 0 || w1 < 0 || w2 < 0 ) continue;
						var z = w0 * pts[0].z + w1 * pts[1].z + w2 * pts[2].z;
						if ( z <= zbuf[py * size + px] ) continue;
						zbuf[py * size + px] = z;
						var o = (py * size * 3 + view * size + px) * 4;
						rgba[o] = (byte)(cr * shade); rgba[o + 1] = (byte)(cg * shade); rgba[o + 2] = (byte)(cb * shade);
					}
				}
			}
		}

		File.WriteAllBytes( outPath, TextureDebug.EncodePng( rgba, size * 3, size ) );
		Console.WriteLine( $"wrote {outPath}: {parts.Count} chunks, {parts.Sum( p => p.idx.Length / 3 )} triangles" );
		return 0;
	}
}
