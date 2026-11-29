namespace Tw3.Formats;

// Declared inside the namespace so they win over the engine's global vector types when this file is linked into the mount.
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

/// <summary>How the leaf cards of a tree (draw calls with a non-zero <see cref="SrtVertexProperty.LeafCardCorner"/>) are turned into static geometry.</summary>
public enum SrtCardMode
{
	/// <summary>Corners not applied: every card collapses to its centre (zero area, invisible).</summary>
	Collapsed,
	/// <summary>Corner (x, y) applied as the tree-space offset (0, -x, y): one quad facing tree +X (the stand-in of <c>srt-mesh</c>; assumed, the game turns cards to the camera).</summary>
	Plane,
	/// <summary><see cref="Plane"/> plus a second copy turned 90 degrees about Z (offset (x, 0, y)), so cards do not vanish edge-on.</summary>
	Cross,
}

/// <summary>One draw call of one LOD as plain triangle data in tree space (metres, Z up, counter-clockwise around the outward normal).</summary>
public sealed class SrtMeshPart
{
	/// <summary>LOD index (0 = most detailed).</summary>
	public int Lod { get; init; }
	/// <summary>Main-pass render state index (the material).</summary>
	public int RenderState { get; init; }
	/// <summary>Leaf / frond geometry: drawn two-sided with alpha test (see <see cref="SrtMeshBuild.IsLeaf"/>).</summary>
	public bool Leaf { get; init; }
	/// <summary>The draw call had non-zero leaf-card corners (camera-facing cards in the game).</summary>
	public bool HasCards { get; init; }
	public required Vector3[] Positions { get; init; }
	/// <summary>Unit-ish vectors (b / 255 * 2 - 1); zero when the state declares no normal.</summary>
	public required Vector3[] Normals { get; init; }
	public required Vector3[] Tangents { get; init; }
	public required Vector2[] Uvs { get; init; }
	/// <summary>
	/// Bitangent sign per vertex, derived from the geometry (the SpeedTree vertex has no sign): +1 when the texture's +v direction dP/dv points along cross( normal, tangent ), else -1
	/// (the MikkTSpace convention; RED meshes are -1 except on mirrored UV islands, and the engine's Vertex default is -1). -1 where the triangles give no answer.
	/// </summary>
	public required float[] TangentSigns { get; init; }
	/// <summary>Per-vertex SpeedTree ambient occlusion (0..1), or null when the state does not declare <see cref="SrtVertexProperty.AmbientOcclusion"/>.</summary>
	public float[]? AmbientOcclusion { get; init; }
	/// <summary>Triangle list, indices into this part's vertices.</summary>
	public required int[] Indices { get; init; }
}

/// <summary>
/// A SpeedTree tree reduced to what a static model needs: per LOD and draw call the triangles with normals, tangents and diffuse texcoords, the material (main-pass render state)
/// with its diffuse and normal texture depot paths, LOD start distances, collision capsules and the bounds of the built geometry. No engine types; the mount converts axes and units.
/// </summary>
public sealed class SrtMeshBuild
{
	public List<SrtMeshPart> Parts { get; } = new();
	/// <summary>Per main-pass render state: diffuse depot path (texture.cache name <c>&lt;srt folder&gt;/&lt;file&gt;</c>), or null.</summary>
	public List<string?> Diffuse { get; } = new();
	/// <summary>Per main-pass render state: normal map depot path, or null.</summary>
	public List<string?> Normal { get; } = new();
	/// <summary>Per main-pass render state: the state's description string ("Atlas", "bark", ...).</summary>
	public List<string> Descriptions { get; } = new();
	public int LodCount { get; private set; }
	/// <summary>Start distance in metres of each LOD (LOD 0 = 0). Assumed spacing, see <see cref="Build"/>.</summary>
	public float[] LodStart { get; private set; } = [];
	public List<SrtCollisionObject> Collision { get; } = new();
	/// <summary>Bounds of the built vertices (tree space; leaf cards expanded as chosen).</summary>
	public Vector3 Min { get; private set; }
	public Vector3 Max { get; private set; }
	/// <summary>Number of vertices whose position lies outside the header bounds by more than 1 cm after card expansion.</summary>
	public int OutsideHeaderBounds { get; private set; }

	/// <summary>The texture.cache name of a texture layer: the bare file name (any folder part dropped) in the folder of the .srt (docs\SPEEDTREE.md "Textures"); null for an empty layer.</summary>
	public static string? TexturePath( string srtPath, string name )
	{
		if ( string.IsNullOrEmpty( name ) )
			return null;

		var path = srtPath.Replace( '\\', '/' );
		var file = name.Replace( '\\', '/' );
		file = file[(file.LastIndexOf( '/' ) + 1)..];
		return path[..(path.LastIndexOf( '/' ) + 1)] + file;
	}

	/// <summary>
	/// Leaf rule (assumed): the draw call has leaf-card corners, or most of its vertices carry GeometryTypeHint 1 (1 on leaf/frond geometry in the samples, 0 on bark),
	/// or its state is described "Atlas" (the leaf atlas states in the samples). Leaves need two-sided drawing (their normals are bent; winding agrees with them only 60%).
	/// </summary>
	public static bool IsLeaf( System.Numerics.Vector4[]? hint, bool hasCards, string description )
	{
		if ( hasCards || description.Equals( "Atlas", StringComparison.OrdinalIgnoreCase ) )
			return true;
		if ( hint is null || hint.Length == 0 )
			return false;

		var leafVertices = 0;
		foreach ( var h in hint )
			if ( h.X > 0.5f )
				leafVertices++;

		return leafVertices * 2 > hint.Length;
	}

	/// <summary>
	/// Builds every LOD of a parsed tree. LOD start distances (assumed): the file's high-detail distance H and low-detail distance L (<see cref="SrtGeometry.LodDistances"/>[0], [1])
	/// spread over the LODs: LOD k (k >= 1) starts at H + (L - H) * (k - 1) / (n - 1) for n LODs, so LOD 1 starts where full detail ends.
	/// </summary>
	public static SrtMeshBuild Build( SrtGeometry g, string srtPath, SrtCardMode cards )
	{
		var r = new SrtMeshBuild();
		for ( var s = 0; s < g.RenderStates3dCount; s++ )
		{
			var state = g.RenderStates[s];
			r.Diffuse.Add( TexturePath( srtPath, state.Textures[0] ) );
			r.Normal.Add( TexturePath( srtPath, state.Textures[1] ) );
			r.Descriptions.Add( state.Description );
		}

		r.LodCount = g.Lods.Count;
		var high = g.LodDistances.Length > 0 ? g.LodDistances[0] : 0;
		var low = g.LodDistances.Length > 1 ? g.LodDistances[1] : high;
		r.LodStart = new float[r.LodCount];
		for ( var k = 1; k < r.LodCount; k++ )
			r.LodStart[k] = high + (low - high) * (k - 1) / Math.Max( 1, r.LodCount - 1 );

		r.Collision.AddRange( g.CollisionObjects );

		var min = new Vector3( float.MaxValue );
		var max = new Vector3( float.MinValue );
		var outside = 0;
		for ( var lod = 0; lod < g.Lods.Count; lod++ )
		{
			foreach ( var dc in g.Lods[lod].DrawCalls )
			{
				if ( dc.VertexCount == 0 || dc.IndexCount < 3 )
					continue;

				var pos = g.ReadProperty( dc, SrtVertexProperty.Position ) ?? throw new InvalidDataException( "srt: draw call without positions" );
				var nrm = g.ReadProperty( dc, SrtVertexProperty.Normal );
				var tan = g.ReadProperty( dc, SrtVertexProperty.Tangent );
				var uv = g.ReadProperty( dc, SrtVertexProperty.DiffuseTexCoords );
				var corner = g.ReadProperty( dc, SrtVertexProperty.LeafCardCorner );
				var hint = g.ReadProperty( dc, SrtVertexProperty.GeometryTypeHint );
				var ao = g.ReadProperty( dc, SrtVertexProperty.AmbientOcclusion );
				var hasCards = corner is not null && corner.Any( c => c.X != 0 || c.Y != 0 || c.Z != 0 );
				var expand = hasCards && cards != SrtCardMode.Collapsed;
				var copies = expand && cards == SrtCardMode.Cross ? 2 : 1;

				var n = dc.VertexCount;
				var positions = new Vector3[n * copies];
				var normals = new Vector3[n * copies];
				var tangents = new Vector3[n * copies];
				var uvs = new Vector2[n * copies];
				var aoValues = ao is not null ? new float[n * copies] : null;
				for ( var copy = 0; copy < copies; copy++ )
				{
					for ( var v = 0; v < n; v++ )
					{
						var p = new Vector3( pos[v].X, pos[v].Y, pos[v].Z );
						var nv = nrm is null ? Vector3.Zero : new Vector3( nrm[v].X, nrm[v].Y, nrm[v].Z ) * 2 - Vector3.One;
						var tv = tan is null ? Vector3.Zero : new Vector3( tan[v].X, tan[v].Y, tan[v].Z ) * 2 - Vector3.One;
						if ( expand )
						{
							var c = corner![v];
							if ( copy == 0 )
								p += new Vector3( 0, -c.X, c.Y );
							else
							{
								// The plane copy turned +90 degrees about Z: (x, y, z) -> (-y, x, z), so the offset (0, -cx, cy) becomes (cx, 0, cy).
								p += new Vector3( c.X, 0, c.Y );
								nv = new Vector3( -nv.Y, nv.X, nv.Z );
								tv = new Vector3( -tv.Y, tv.X, tv.Z );
							}
						}

						var i = copy * n + v;
						positions[i] = p;
						normals[i] = nv;
						tangents[i] = tv;
						uvs[i] = uv is null ? Vector2.Zero : new Vector2( uv[v].X, uv[v].Y );
						if ( aoValues is not null )
							aoValues[i] = Math.Clamp( ao![v].X, 0f, 1f );
						min = Vector3.Min( min, p );
						max = Vector3.Max( max, p );
						if ( copy == 0 && ( p.X < g.BoundsMin.X - 0.01f || p.Y < g.BoundsMin.Y - 0.01f || p.Z < g.BoundsMin.Z - 0.01f || p.X > g.BoundsMax.X + 0.01f || p.Y > g.BoundsMax.Y + 0.01f || p.Z > g.BoundsMax.Z + 0.01f ) )
							outside++;
					}
				}

				var source = g.ReadIndices( dc );
				var indices = new int[source.Length * copies];
				for ( var copy = 0; copy < copies; copy++ )
					for ( var i = 0; i < source.Length; i++ )
						indices[copy * source.Length + i] = source[i] + copy * n;

				// Drop a trailing partial triangle (none in the install: every index count is a multiple of 3).
				var whole = indices.Length - indices.Length % 3;
				if ( whole != indices.Length )
					indices = indices[..whole];

				var signs = TangentSigns( positions, normals, tangents, uvs, indices );
				r.Parts.Add( new SrtMeshPart
				{
					Lod = lod,
					RenderState = dc.RenderStateIndex,
					Leaf = IsLeaf( hint, hasCards, g.RenderStates[dc.RenderStateIndex].Description ),
					HasCards = hasCards,
					Positions = positions,
					Normals = normals,
					Tangents = tangents,
					Uvs = uvs,
					TangentSigns = signs,
					AmbientOcclusion = aoValues,
					Indices = indices,
				} );
			}
		}

		if ( r.Parts.Count == 0 )
		{
			min = g.BoundsMin;
			max = g.BoundsMax;
		}

		r.Min = min;
		r.Max = max;
		r.OutsideHeaderBounds = outside;
		return r;
	}

	/// <summary>Per vertex: the sign of the sum over its triangles of dot( cross( N, T ), dP/dv ) (area weighted through the unnormalised dP/dv); -1 when that sum is 0.</summary>
	public static float[] TangentSigns( Vector3[] positions, Vector3[] normals, Vector3[] tangents, Vector2[] uvs, int[] indices )
	{
		var sum = new float[positions.Length];
		for ( var t = 0; t + 2 < indices.Length; t += 3 )
		{
			int a = indices[t], b = indices[t + 1], c = indices[t + 2];
			var e1 = positions[b] - positions[a];
			var e2 = positions[c] - positions[a];
			var d1 = uvs[b] - uvs[a];
			var d2 = uvs[c] - uvs[a];
			var det = d1.X * d2.Y - d2.X * d1.Y;
			if ( MathF.Abs( det ) < 1e-12f )
				continue;

			// dP/dv from e1 = du1 dP/du + dv1 dP/dv, e2 = du2 dP/du + dv2 dP/dv; the sign of det is kept so mirrored islands flip.
			var dPdv = (e2 * d1.X - e1 * d2.X) / det;
			foreach ( var v in new[] { a, b, c } )
				sum[v] += Vector3.Dot( Vector3.Cross( normals[v], tangents[v] ), dPdv );
		}

		var signs = new float[positions.Length];
		for ( var v = 0; v < signs.Length; v++ )
			signs[v] = sum[v] > 0 ? 1 : -1;

		return signs;
	}
}
