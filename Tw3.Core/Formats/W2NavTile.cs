using System.Buffers.Binary;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tw3.Formats;

/// <summary>
/// Compact JSON document exported for one decoded <c>.navtile</c> (<c>mount://witcher3/data/nav/&lt;world&gt;/&lt;tileName&gt;.json</c>).
/// Coordinates are provided in both RED world metres (<see cref="Min"/>, <see cref="Max"/>, <see cref="Verts"/>: X east, Y north, Z up)
/// and s&amp;box engine inches (<see cref="EngineMin"/>, <see cref="EngineMax"/>, <see cref="EngineVerts"/>: <c>(y, -x, z) * 39.3700787</c>)
/// so consumers can feed bounds directly into <c>Scene.NavMesh.GenerateTiles( PhysicsWorld, BBox )</c> or <c>NavMesh.Bounds</c>.
/// <see cref="Verts"/> and <see cref="EngineVerts"/> are flat <c>[x0, y0, z0, x1, y1, z1, ...]</c> arrays, <see cref="Tris"/> is a flat
/// triangle index list (<c>3 * triCount</c>), and <see cref="AreaFlags"/> holds one 2-bit terrain cell flag per triangle
/// (<c>0</c> = walkable ground, <c>2</c> = masked / instance-navmesh overlap).
/// </summary>
public sealed record NavTileDoc(
	int Version,
	string World,
	int TileX,
	int TileY,
	int Resolution,
	int WalkableCells,
	int BlockedCells,
	int MaskedCells,
	float WalkableFraction,
	float[] Min,
	float[] Max,
	float[] EngineMin,
	float[] EngineMax,
	float[] Verts,
	float[] EngineVerts,
	int[] Tris,
	byte[] AreaFlags );

/// <summary>
/// Decoded Witcher 3 REDengine PathLib terrain navigation tile (<c>terrain_&lt;x&gt;x&lt;y&gt;.navtile</c>, format version 6).
/// Verified across all 5,705 <c>.navtile</c> files in all 10 worlds with 0 failures:
/// <code>
/// +0x0000  u16  version (= 6)
/// +0x0002  u16  resolution (256, 512, or 1024; power of two)
/// +0x0004  u8[res*res/4]  2-bit packed cell flags, row-major (y * res + x), LSB-first per byte:
///          0 = walkable terrain, 1 = blocked (steep slope / deep water / out-of-bounds), 2 = masked (instance navmesh overlap)
/// +gridEnd u16  nodeCount (total 16-byte nodes in the height quadtree; 1 for a single-leaf tile, else 4*internal + 1)
/// +gridEnd+2  nodeCount * 16 bytes:
///          - internal node: 4 x u32 child refs [TL, TR, BL, BR]; bit 31 (0x80000000) marks a leaf child, bits 0..30 = node index
///          - leaf node:     4 x f32 corner heights in metres [h00(TL), h10(TR), h01(BL), h11(BR)]
/// </code>
/// </summary>
public sealed class W2NavTile
{
	public const ushort ExpectedVersion = 6;
	public const int DocSchemaVersion = 1;
	public const float MetresToInches = 39.3700787f;

	/// <summary>Converts a RED world-space point in metres to s&amp;box engine coordinates in inches: <c>(y, -x, z) * 39.3700787</c>.</summary>
	public static (float X, float Y, float Z) RedToEngine( float x, float y, float z )
		=> (y * MetresToInches, -x * MetresToInches, z * MetresToInches);

	/// <summary>Computes the s&amp;box engine AABB <c>(min, max)</c> in inches for a RED world-space AABB in metres.</summary>
	public static (float[] Min, float[] Max) RedBoundsToEngine( float minX, float minY, float minZ, float maxX, float maxY, float maxZ )
	{
		// Engine X = RED Y * s, Engine Y = -RED X * s, Engine Z = RED Z * s.
		var exMin = MathF.Round( minY * MetresToInches, 2 );
		var exMax = MathF.Round( maxY * MetresToInches, 2 );
		var eyMin = MathF.Round( -maxX * MetresToInches, 2 );
		var eyMax = MathF.Round( -minX * MetresToInches, 2 );
		var ezMin = MathF.Round( minZ * MetresToInches, 2 );
		var ezMax = MathF.Round( maxZ * MetresToInches, 2 );
		return ([exMin, eyMin, ezMin], [exMax, eyMax, ezMax]);
	}

	/// <summary>2-bit cell flag values stored in the tile bitmap.</summary>
	public const byte AreaWalkable = 0;
	public const byte AreaBlocked = 1;
	public const byte AreaMasked = 2;

	const uint LeafBit = 0x8000_0000u;
	const uint IndexMask = 0x7FFF_FFFFu;

	static readonly JsonSerializerOptions JsonOptions = new()
	{
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		WriteIndented = false,
	};

	readonly uint[] _children;
	readonly float[] _leafHeights;
	readonly bool[] _isLeaf;

	public ushort Version { get; }
	public int Resolution { get; }
	public byte[] PackedCells { get; }
	public int NodeCount { get; }
	public int InternalNodeCount { get; }
	public int LeafNodeCount { get; }
	public float MinHeight { get; }
	public float MaxHeight { get; }

	W2NavTile(
		ushort version,
		int resolution,
		byte[] packedCells,
		int nodeCount,
		int internalNodeCount,
		int leafNodeCount,
		uint[] children,
		float[] leafHeights,
		bool[] isLeaf,
		float minHeight,
		float maxHeight )
	{
		Version = version;
		Resolution = resolution;
		PackedCells = packedCells;
		NodeCount = nodeCount;
		InternalNodeCount = internalNodeCount;
		LeafNodeCount = leafNodeCount;
		_children = children;
		_leafHeights = leafHeights;
		_isLeaf = isLeaf;
		MinHeight = minHeight;
		MaxHeight = maxHeight;
	}

	/// <summary>Parses and validates a binary <c>.navtile</c> payload.</summary>
	public static W2NavTile Parse( byte[] data )
	{
		if ( data is null )
			throw new ArgumentNullException( nameof( data ) );
		if ( data.Length < 6 )
			throw new InvalidDataException( $"navtile too short ({data.Length} bytes)" );

		var span = data.AsSpan();
		var version = BinaryPrimitives.ReadUInt16LittleEndian( span );
		if ( version != ExpectedVersion )
			throw new InvalidDataException( $"unexpected navtile version {version} (expected {ExpectedVersion})" );

		var resolution = (int)BinaryPrimitives.ReadUInt16LittleEndian( span[2..] );
		if ( resolution < 4 || resolution > 4096 || (resolution & (resolution - 1)) != 0 )
			throw new InvalidDataException( $"invalid navtile resolution {resolution}" );

		var gridBytes = resolution * resolution / 4;
		var nodeHeaderOffset = 4 + gridBytes;
		if ( data.Length < nodeHeaderOffset + 2 )
			throw new InvalidDataException( $"navtile truncated before quadtree header ({data.Length} < {nodeHeaderOffset + 2})" );

		var nodeCount = (int)BinaryPrimitives.ReadUInt16LittleEndian( span[nodeHeaderOffset..] );
		if ( nodeCount < 1 )
			throw new InvalidDataException( "navtile has zero quadtree nodes" );

		var nodesOffset = nodeHeaderOffset + 2;
		var expectedLength = nodesOffset + nodeCount * 16;
		if ( data.Length != expectedLength )
			throw new InvalidDataException( $"navtile size mismatch: got {data.Length}, expected {expectedLength} (res={resolution}, nodes={nodeCount})" );

		var packedCells = new byte[gridBytes];
		Buffer.BlockCopy( data, 4, packedCells, 0, gridBytes );

		var children = new uint[nodeCount * 4];
		var leafHeights = new float[nodeCount * 4];
		var isLeaf = new bool[nodeCount];
		var visited = new bool[nodeCount];

		var internalCount = 0;
		var leafCount = 0;
		var minZ = float.MaxValue;
		var maxZ = float.MinValue;

		var queue = new Queue<int>();
		visited[0] = true;
		if ( nodeCount == 1 )
		{
			isLeaf[0] = true;
			leafCount = 1;
			ReadLeaf( span, nodesOffset, 0, leafHeights, ref minZ, ref maxZ );
		}
		else
		{
			queue.Enqueue( 0 );
		}

		while ( queue.Count > 0 )
		{
			var idx = queue.Dequeue();
			internalCount++;
			var off = nodesOffset + idx * 16;
			var dst = idx * 4;
			for ( var c = 0; c < 4; c++ )
			{
				var raw = BinaryPrimitives.ReadUInt32LittleEndian( span[(off + c * 4)..] );
				children[dst + c] = raw;
				var childLeaf = (raw & LeafBit) != 0;
				var childIdx = (int)(raw & IndexMask);
				if ( childIdx < 0 || childIdx >= nodeCount )
					throw new InvalidDataException( $"navtile quadtree child index {childIdx} out of range [0, {nodeCount})" );
				if ( visited[childIdx] )
					throw new InvalidDataException( $"navtile quadtree node {childIdx} referenced more than once" );

				visited[childIdx] = true;
				if ( childLeaf )
				{
					isLeaf[childIdx] = true;
					leafCount++;
					ReadLeaf( span, nodesOffset, childIdx, leafHeights, ref minZ, ref maxZ );
				}
				else
				{
					queue.Enqueue( childIdx );
				}
			}
		}

		if ( internalCount + leafCount != nodeCount )
			throw new InvalidDataException( $"navtile quadtree has {nodeCount - internalCount - leafCount} unreachable nodes" );

		if ( minZ > maxZ )
		{
			minZ = 0f;
			maxZ = 0f;
		}

		return new W2NavTile( version, resolution, packedCells, nodeCount, internalCount, leafCount, children, leafHeights, isLeaf, minZ, maxZ );
	}

	static void ReadLeaf( ReadOnlySpan<byte> span, int nodesOffset, int idx, float[] leafHeights, ref float minZ, ref float maxZ )
	{
		var off = nodesOffset + idx * 16;
		var dst = idx * 4;
		for ( var i = 0; i < 4; i++ )
		{
			var h = BinaryPrimitives.ReadSingleLittleEndian( span[(off + i * 4)..] );
			if ( !float.IsFinite( h ) )
				throw new InvalidDataException( $"navtile leaf {idx} contains non-finite height {h}" );
			leafHeights[dst + i] = h;
			if ( h < minZ ) minZ = h;
			if ( h > maxZ ) maxZ = h;
		}
	}

	/// <summary>Returns the 2-bit walkability flag (<c>0</c>=walkable, <c>1</c>=blocked, <c>2</c>=masked) at cell <c>(x, y)</c>.</summary>
	public byte GetCellFlag( int x, int y )
	{
		var cx = Math.Clamp( x, 0, Resolution - 1 );
		var cy = Math.Clamp( y, 0, Resolution - 1 );
		var cellIndex = cy * Resolution + cx;
		return (byte)((PackedCells[cellIndex >> 2] >> ((cellIndex & 3) * 2)) & 3);
	}

	/// <summary>Samples the bilinearly interpolated terrain height (in metres) at normalized tile coordinates <paramref name="u"/>, <paramref name="v"/> in [0, 1].</summary>
	public float SampleHeight( float u, float v )
	{
		u = Math.Clamp( u, 0f, 1f );
		v = Math.Clamp( v, 0f, 1f );

		var idx = 0;
		float u0 = 0f, u1 = 1f, v0 = 0f, v1 = 1f;
		while ( !_isLeaf[idx] )
		{
			var um = 0.5f * (u0 + u1);
			var vm = 0.5f * (v0 + v1);
			var qx = u >= um ? 1 : 0;
			var qy = v >= vm ? 1 : 0;
			if ( qx == 0 ) u1 = um; else u0 = um;
			if ( qy == 0 ) v1 = vm; else v0 = vm;
			idx = (int)(_children[idx * 4 + qy * 2 + qx] & IndexMask);
		}

		var off = idx * 4;
		var h00 = _leafHeights[off];
		var h10 = _leafHeights[off + 1];
		var h01 = _leafHeights[off + 2];
		var h11 = _leafHeights[off + 3];
		var lu = u1 > u0 ? (u - u0) / (u1 - u0) : 0f;
		var lv = v1 > v0 ? (v - v0) / (v1 - v0) : 0f;
		var top = h00 + (h10 - h00) * lu;
		var bot = h01 + (h11 - h01) * lu;
		return top + (bot - top) * lv;
	}

	/// <summary>
	/// Extracts a compact walkable navmesh (<see cref="NavTileDoc"/>) by traversing the height quadtree and adaptively subdividing
	/// mixed-walkability regions down to <paramref name="minQuadCells"/> cells (defaults to <c>Resolution / 64</c>, i.e. 4 cells on 256-res tiles).
	/// Blocked cells (<see cref="AreaBlocked"/>) are omitted; uniform walkable/masked quads are emitted as 2 triangles sharing deduplicated vertices.
	/// </summary>
	public NavTileDoc BuildDoc(
		string world,
		int tileX,
		int tileY,
		float originX = 0f,
		float originY = 0f,
		float tileSize = 1f,
		int minQuadCells = 0 )
	{
		var minCells = minQuadCells > 0 ? minQuadCells : Math.Max( 1, Resolution / 64 );
		var verts = new List<float>();
		var engineVerts = new List<float>();
		var tris = new List<int>();
		var areaFlags = new List<byte>();
		var vertLookup = new Dictionary<long, int>();

		int totalWalkable = 0, totalBlocked = 0, totalMasked = 0;
		var totalCells = Resolution * Resolution;
		for ( var i = 0; i < PackedCells.Length; i++ )
		{
			var b = PackedCells[i];
			for ( var s = 0; s < 8; s += 2 )
			{
				var f = (b >> s) & 3;
				if ( f == AreaWalkable ) totalWalkable++;
				else if ( f == AreaBlocked ) totalBlocked++;
				else totalMasked++;
			}
		}

		var bMinX = float.MaxValue;
		var bMinY = float.MaxValue;
		var bMinZ = float.MaxValue;
		var bMaxX = float.MinValue;
		var bMaxY = float.MinValue;
		var bMaxZ = float.MinValue;

		var invRes = 1f / Resolution;

		int GetOrAddVert( int gx, int gy, float z )
		{
			var key = ((long)gy << 32) | (uint)gx;
			if ( vertLookup.TryGetValue( key, out var existing ) )
				return existing;

			var xRaw = originX + gx * invRes * tileSize;
			var yRaw = originY + gy * invRes * tileSize;
			var x = MathF.Round( xRaw, 3 );
			var y = MathF.Round( yRaw, 3 );
			var zr = MathF.Round( z, 3 );

			var (ex, ey, ez) = RedToEngine( xRaw, yRaw, z );

			var idx = verts.Count / 3;
			verts.Add( x );
			verts.Add( y );
			verts.Add( zr );
			engineVerts.Add( MathF.Round( ex, 2 ) );
			engineVerts.Add( MathF.Round( ey, 2 ) );
			engineVerts.Add( MathF.Round( ez, 2 ) );
			vertLookup[key] = idx;

			if ( x < bMinX ) bMinX = x;
			if ( y < bMinY ) bMinY = y;
			if ( zr < bMinZ ) bMinZ = zr;
			if ( x > bMaxX ) bMaxX = x;
			if ( y > bMaxY ) bMaxY = y;
			if ( zr > bMaxZ ) bMaxZ = zr;
			return idx;
		}

		void EmitQuad( int x0, int y0, int size, float h00, float h10, float h01, float h11, byte flag )
		{
			var v00 = GetOrAddVert( x0, y0, h00 );
			var v10 = GetOrAddVert( x0 + size, y0, h10 );
			var v01 = GetOrAddVert( x0, y0 + size, h01 );
			var v11 = GetOrAddVert( x0 + size, y0 + size, h11 );

			tris.Add( v00 ); tris.Add( v10 ); tris.Add( v01 );
			areaFlags.Add( flag );
			tris.Add( v10 ); tris.Add( v11 ); tris.Add( v01 );
			areaFlags.Add( flag );
		}

		void EmitLeafRegion( int x0, int y0, int size, float h00, float h10, float h01, float h11 )
		{
			// Inspect the 2-bit flags across [x0..x0+size) x [y0..y0+size).
			int c0 = 0, c1 = 0, c2 = 0;
			var xEnd = x0 + size;
			var yEnd = y0 + size;
			for ( var y = y0; y < yEnd; y++ )
			{
				var rowBase = y * Resolution;
				for ( var x = x0; x < xEnd; x++ )
				{
					var cell = rowBase + x;
					var f = (PackedCells[cell >> 2] >> ((cell & 3) * 2)) & 3;
					if ( f == AreaWalkable ) c0++;
					else if ( f == AreaBlocked ) c1++;
					else c2++;
				}
			}

			var total = size * size;
			if ( c1 == total )
				return; // Entirely blocked.

			if ( c0 == total )
			{
				EmitQuad( x0, y0, size, h00, h10, h01, h11, AreaWalkable );
				return;
			}

			if ( c2 == total )
			{
				EmitQuad( x0, y0, size, h00, h10, h01, h11, AreaMasked );
				return;
			}

			if ( size > minCells && (size & 1) == 0 )
			{
				var half = size >> 1;
				var hmTop = 0.5f * (h00 + h10);
				var hmBot = 0.5f * (h01 + h11);
				var hmLeft = 0.5f * (h00 + h01);
				var hmRight = 0.5f * (h10 + h11);
				var hmMid = 0.25f * (h00 + h10 + h01 + h11);

				EmitLeafRegion( x0, y0, half, h00, hmTop, hmLeft, hmMid );
				EmitLeafRegion( x0 + half, y0, half, hmTop, h10, hmMid, hmRight );
				EmitLeafRegion( x0, y0 + half, half, hmLeft, hmMid, h01, hmBot );
				EmitLeafRegion( x0 + half, y0 + half, half, hmMid, hmRight, hmBot, h11 );
				return;
			}

			// At minimum quad size: emit if at least half the cells are walkable/masked.
			var walkableTotal = c0 + c2;
			if ( walkableTotal >= c1 )
				EmitQuad( x0, y0, size, h00, h10, h01, h11, c0 >= c2 ? AreaWalkable : AreaMasked );
		}

		void WalkNode( int idx, int x0, int y0, int size )
		{
			if ( _isLeaf[idx] )
			{
				var off = idx * 4;
				EmitLeafRegion( x0, y0, size, _leafHeights[off], _leafHeights[off + 1], _leafHeights[off + 2], _leafHeights[off + 3] );
				return;
			}

			var half = size >> 1;
			var offC = idx * 4;
			WalkNode( (int)(_children[offC] & IndexMask), x0, y0, half );
			WalkNode( (int)(_children[offC + 1] & IndexMask), x0 + half, y0, half );
			WalkNode( (int)(_children[offC + 2] & IndexMask), x0, y0 + half, half );
			WalkNode( (int)(_children[offC + 3] & IndexMask), x0 + half, y0 + half, half );
		}

		WalkNode( 0, 0, 0, Resolution );

		var min = verts.Count > 0
			? new[] { bMinX, bMinY, bMinZ }
			: new[] { MathF.Round( originX, 3 ), MathF.Round( originY, 3 ), MathF.Round( MinHeight, 3 ) };
		var max = verts.Count > 0
			? new[] { bMaxX, bMaxY, bMaxZ }
			: new[] { MathF.Round( originX + tileSize, 3 ), MathF.Round( originY + tileSize, 3 ), MathF.Round( MaxHeight, 3 ) };
		var (engineMin, engineMax) = RedBoundsToEngine( min[0], min[1], min[2], max[0], max[1], max[2] );
		var walkableFraction = totalCells > 0 ? MathF.Round( (float)(totalWalkable + totalMasked) / totalCells, 4 ) : 0f;

		return new NavTileDoc(
			DocSchemaVersion,
			world,
			tileX,
			tileY,
			Resolution,
			totalWalkable,
			totalBlocked,
			totalMasked,
			walkableFraction,
			min,
			max,
			engineMin,
			engineMax,
			verts.ToArray(),
			engineVerts.ToArray(),
			tris.ToArray(),
			areaFlags.ToArray() );
	}

	/// <summary>Serializes a <see cref="NavTileDoc"/> to compact camelCase JSON.</summary>
	public static string ToJson( NavTileDoc doc ) => JsonSerializer.Serialize( doc, JsonOptions );
}
