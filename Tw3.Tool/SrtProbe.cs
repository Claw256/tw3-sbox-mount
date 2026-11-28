using System.Globalization;
using System.Numerics;
using System.Text;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>
/// SpeedTree (.srt) probes: srt-sweep (whole-install parse with SrtTree + SrtGeometry and invariant checks) and
/// srt-mesh (one file: strings, render states, vertex declarations, LODs and draw calls; optional OBJ for a visual check).
/// Findings in docs\SPEEDTREE.md.
/// </summary>
static class SrtProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	static string F( float v ) => v.ToString( "0.####", CultureInfo.InvariantCulture );

	const string TextureCachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\texture.cache";

	/// <summary>
	/// Resolves a texture file name of an .srt: SpeedTree textures are texture.cache entries named "&lt;srt folder&gt;\&lt;file name&gt;.dds"
	/// (not .xbm resources). Falls back to any cache entry or .xbm with the same file name to report how the misses look.
	/// </summary>
	static (string Kind, string? Path) ResolveTexture( TextureCache cache, Dictionary<string, List<string>> byName, string srtPath, string name )
	{
		if ( name.Length == 0 )
			return ("empty", null);
		var file = name.Replace( '\\', '/' ).Split( '/' ).Last().ToLowerInvariant();
		var dir = srtPath[..(srtPath.LastIndexOf( '/' ) + 1)];
		if ( cache.ByPath.ContainsKey( dir + file ) )
			return ("texture.cache, srt folder", dir + file);
		if ( byName.TryGetValue( file, out var list ) )
			return list.Count == 1 ? ("texture.cache, other folder (unique name)", list[0]) : ($"texture.cache, other folder ({list.Count} candidates)", list[0]);
		var stem = Path.GetFileNameWithoutExtension( file );
		if ( byName.TryGetValue( stem + ".xbm", out var xl ) )
			return ("only an .xbm of that name", xl[0]);
		return ("missing", null);
	}

	static Dictionary<string, List<string>> NameTable( BundleIndex index, TextureCache cache )
	{
		var byName = new Dictionary<string, List<string>>();
		foreach ( var p in cache.Paths.Concat( index.Files.Keys.Where( k => k.EndsWith( ".xbm", StringComparison.OrdinalIgnoreCase ) ) ) )
		{
			var file = p[(p.LastIndexOf( '/' ) + 1)..].ToLowerInvariant();
			if ( !byName.TryGetValue( file, out var l ) ) byName[file] = l = new List<string>();
			l.Add( p );
		}
		return byName;
	}

	// Tw3.Tool srt-sweep - parse every .srt with SrtTree and SrtGeometry and check the invariants listed in docs\SPEEDTREE.md.
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );
		using var cache = TextureCache.Open( TextureCachePath );
		var xbmByName = NameTable( index, cache );

		int files = 0, treeFail = 0, geoFail = 0, declBad = 0, idxBad = 0, triBad = 0, lodMono = 0, posOutside = 0, bbStates = 0;
		long verts = 0, tris = 0, drawCalls = 0, states = 0;
		var failures = new Dictionary<string, int>();
		var signatures = new Dictionary<string, int>();
		var lodCounts = new Dictionary<string, int>();
		var dcPerLod = new Dictionary<string, int>();
		var vertexSizes = new Dictionary<string, int>();
		var propFormats = new Dictionary<string, int>();
		var stateWords = new Dictionary<string, int>();
		var descriptions = new Dictionary<string, int>();
		var trailing = new Dictionary<string, int>();
		var userStrings = new Dictionary<string, int>();
		var shaderPaths = new Dictionary<string, int>();
		var texKinds = new Dictionary<string, int>();
		var texLayers = new Dictionary<string, int>();
		var geomHints = new Dictionary<string, int>();
		var collisionCounts = new Dictionary<string, int>();
		var billboardCounts = new Dictionary<string, int>();
		var horizontal = new Dictionary<string, int>();
		var declExamples = new List<string>();
		var missingTex = new List<string>();
		var oddExamples = new List<string>();
		var distinctTex = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		float maxOut = 0, maxNormErr = 0, maxTanErr = 0, minUv = 1e9f, maxUv = -1e9f, maxDot = 0;
		double sumNormErr = 0; long normCount = 0, badNormals = 0, badTangents = 0;
		long windPos = 0, windNeg = 0, windPosLeaf = 0, windNegLeaf = 0;
		int cornerCalls = 0, cornerNonZero = 0, lodPosDiffers = 0, lodPosCalls = 0, aoCalls = 0;
		var cornerExamples = new List<string>();
		float maxCorner = 0;
		float minFill = 1e9f; string minFillPath = "";
		float maxIdxRatio = 0;
		var sizeVsBounds = new List<(float ratio, string path)>();

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".srt", StringComparison.OrdinalIgnoreCase ) ).OrderBy( f => f.Key ) )
		{
			files++;
			SrtTree t;
			try { t = SrtTree.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { treeFail++; Bump( failures, "tree: " + ex.Message[..Math.Min( 70, ex.Message.Length )] ); continue; }
			Bump( signatures, t.Signature );

			SrtGeometry g;
			try { g = SrtGeometry.Parse( t ); }
			catch ( Exception ex )
			{
				geoFail++;
				var msg = System.Text.RegularExpressions.Regex.Replace( ex.Message, @"0x[0-9A-F]+|\d+", "#" );
				Bump( failures, "geometry: " + msg[..Math.Min( 90, msg.Length )] );
				if ( geoFail <= 8 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" );
				continue;
			}

			Bump( lodCounts, g.Lods.Count.ToString() );
			Bump( collisionCounts, g.CollisionObjects.Count.ToString() );
			Bump( billboardCounts, g.VerticalBillboards.TexCoords.Length.ToString() );
			Bump( horizontal, g.HorizontalBillboard.Present ? "present" : "absent" );
			Bump( trailing, $"'{g.TrailingString}'" );
			foreach ( var u in g.UserStrings ) if ( u.Length > 0 ) Bump( userStrings, u );
			var ld = g.LodDistances;
			if ( !(ld[0] <= ld[1] && ld[1] <= ld[2] && ld[2] <= ld[3]) ) { lodMono++; if ( oddExamples.Count < 10 ) oddExamples.Add( $"LOD distances {string.Join( ", ", ld.Select( F ) )}: {path}" ); }

			for ( var i = 0; i < g.RenderStates.Count; i++ )
			{
				var s = g.RenderStates[i];
				states++;
				var kind = i < g.RenderStates3dCount ? "main" : i < 2 * g.RenderStates3dCount ? "depth" : "billboard";
				if ( kind == "billboard" ) bbStates++;
				Bump( stateWords, $"{kind} state {(i == 0 ? "0" : ">0")}: word0 {(s.Word0 < g.Strings.Count ? $"string '{Short( g.Strings[(int)s.Word0] )}'" : s.Word0.ToString())}, word1 {(s.Word1 != 0 && s.Word1 < g.Strings.Count ? $"string '{Short( g.Strings[(int)s.Word1] )}'" : s.Word1.ToString())}" );
				if ( i == 0 && s.Word1 < g.Strings.Count ) Bump( shaderPaths, g.Strings[(int)s.Word1] );
				Bump( descriptions, $"{kind}: '{s.Description}'" );
				if ( kind == "billboard" && s.VertexSize > 1024 ) continue;
				Bump( vertexSizes, $"{kind} {s.VertexSize}" );
				if ( kind == "main" )
				{
					var err = SrtGeometry.CheckDeclaration( s );
					if ( err != null ) { declBad++; if ( declExamples.Count < 8 ) declExamples.Add( $"{path} state {i}: {err}" ); }
					for ( var p = 0; p < s.Properties.Length; p++ )
						if ( s.Properties[p].IsPresent )
							Bump( propFormats, $"{(SrtVertexProperty)p,-26} format {s.Properties[p].Format,-6} components {s.Properties[p].ComponentCount}" );
					for ( var l = 0; l < 8; l++ )
					{
						var name = s.Textures[l];
						if ( name.Length == 0 ) continue;
						Bump( texLayers, $"{l} {SrtRenderState.TextureLayerNames[l]}" );
						var (k, _) = ResolveTexture( cache, xbmByName, path, name );
						Bump( texKinds, k );
						distinctTex.Add( name );
						if ( k == "missing" && missingTex.Count < 12 ) missingTex.Add( $"{name} ({path})" );
					}
				}
			}

			var lodNo = 0;
			Vector3 lo = new( 1e9f ), hi = new( -1e9f );
			foreach ( var lod in g.Lods )
			{
				Bump( dcPerLod, lod.DrawCalls.Count.ToString() );
				foreach ( var dc in lod.DrawCalls )
				{
					drawCalls++;
					verts += dc.VertexCount;
					if ( dc.IndexCount % 3 != 0 ) triBad++;
					tris += dc.IndexCount / 3;
					var idx = g.ReadIndices( dc );
					if ( idx.Any( x => x >= dc.VertexCount ) ) idxBad++;
					if ( dc.VertexCount > 0 ) maxIdxRatio = Math.Max( maxIdxRatio, idx.Length == 0 ? 0 : (idx.Max() + 1f) / dc.VertexCount );

					var pos = g.ReadProperty( dc, SrtVertexProperty.Position );
					var nrm = g.ReadProperty( dc, SrtVertexProperty.Normal );
					var tan = g.ReadProperty( dc, SrtVertexProperty.Tangent );
					var uv = g.ReadProperty( dc, SrtVertexProperty.DiffuseTexCoords );
					var hint = g.ReadProperty( dc, SrtVertexProperty.GeometryTypeHint );
					var corner = g.ReadProperty( dc, SrtVertexProperty.LeafCardCorner );
					var lodPos = g.ReadProperty( dc, SrtVertexProperty.LodPosition );
					if ( corner != null )
					{
						cornerCalls++;
						var m = corner.Max( c => Math.Max( Math.Abs( c.X ), Math.Max( Math.Abs( c.Y ), Math.Abs( c.Z ) ) ) );
						maxCorner = Math.Max( maxCorner, m );
						if ( m > 0 ) { cornerNonZero++; if ( cornerExamples.Count < 6 ) cornerExamples.Add( $"{path} LOD {lodNo} state {dc.RenderStateIndex} max |corner| {F( m )}" ); }
					}
					if ( lodPos != null && pos != null )
					{
						lodPosCalls++;
						if ( Enumerable.Range( 0, pos.Length ).Any( v => Vector4.Distance( pos[v], lodPos[v] ) > 1e-4f ) ) lodPosDiffers++;
					}
					if ( pos != null )
						foreach ( var p in pos )
						{
							var v = new Vector3( p.X, p.Y, p.Z );
							if ( lodNo == 0 ) { lo = Vector3.Min( lo, v ); hi = Vector3.Max( hi, v ); }
							var o = Math.Max( Math.Max( Math.Max( g.BoundsMin.X - v.X, v.X - g.BoundsMax.X ), Math.Max( g.BoundsMin.Y - v.Y, v.Y - g.BoundsMax.Y ) ), Math.Max( g.BoundsMin.Z - v.Z, v.Z - g.BoundsMax.Z ) );
							if ( o > 0.01f ) posOutside++;
							maxOut = Math.Max( maxOut, o );
						}
					if ( nrm != null )
						for ( var v = 0; v < nrm.Length; v++ )
						{
							var n = new Vector3( nrm[v].X, nrm[v].Y, nrm[v].Z ) * 2 - Vector3.One;
							var e = Math.Abs( n.Length() - 1 );
							maxNormErr = Math.Max( maxNormErr, e ); sumNormErr += e; normCount++;
							if ( e > 0.05f ) badNormals++;
							if ( tan != null )
							{
								var tv = new Vector3( tan[v].X, tan[v].Y, tan[v].Z ) * 2 - Vector3.One;
								maxTanErr = Math.Max( maxTanErr, Math.Abs( tv.Length() - 1 ) );
								if ( Math.Abs( tv.Length() - 1 ) > 0.05f ) badTangents++;
								maxDot = Math.Max( maxDot, Math.Abs( Vector3.Dot( Vector3.Normalize( n ), Vector3.Normalize( tv ) ) ) );
							}
						}
					if ( pos != null && nrm != null )
					{
						// Winding: sign of the geometric normal (b - a) x (c - a) against the summed vertex normals.
						var leaf = hint != null && hint[0].X > 0.5f;
						for ( var i = 0; i + 2 < idx.Length; i += 3 )
						{
							Vector3 P( int k ) => new( pos[idx[k]].X, pos[idx[k]].Y, pos[idx[k]].Z );
							Vector3 N( int k ) => new Vector3( nrm[idx[k]].X, nrm[idx[k]].Y, nrm[idx[k]].Z ) * 2 - Vector3.One;
							var gn = Vector3.Cross( P( i + 1 ) - P( i ), P( i + 2 ) - P( i ) );
							if ( gn.LengthSquared() < 1e-12f ) continue;
							var d = Vector3.Dot( gn, N( i ) + N( i + 1 ) + N( i + 2 ) );
							if ( leaf ) { if ( d > 0 ) windPosLeaf++; else windNegLeaf++; }
							else { if ( d > 0 ) windPos++; else windNeg++; }
						}
					}
					if ( uv != null ) foreach ( var u in uv ) { minUv = Math.Min( minUv, Math.Min( u.X, u.Y ) ); maxUv = Math.Max( maxUv, Math.Max( u.X, u.Y ) ); }
					if ( hint != null ) foreach ( var h in hint ) Bump( geomHints, F( h.X ) );
				}
				lodNo++;
			}
			if ( lo.X <= hi.X )
			{
				// How much of the header bounds the LOD 0 geometry fills (1 = exactly).
				var be = g.BoundsMax - g.BoundsMin;
				var ge = hi - lo;
				var fill = Math.Min( be.X > 0 ? ge.X / be.X : 1, Math.Min( be.Y > 0 ? ge.Y / be.Y : 1, be.Z > 0 ? ge.Z / be.Z : 1 ) );
				if ( fill < minFill ) { minFill = fill; minFillPath = path; }
				sizeVsBounds.Add( (fill, path) );
			}
		}

		Console.WriteLine( $".srt {files} files: SrtTree failed {treeFail}, SrtGeometry failed {geoFail}, parsed {files - treeFail - geoFail}" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  fail {n,4}  {k}" );
		Print( "signature", signatures );
		Console.WriteLine( $"LOD distances not increasing: {lodMono}" );
		Print( "LOD count", lodCounts );
		Print( "draw calls per LOD", dcPerLod );
		Console.WriteLine( $"draw calls {drawCalls}, vertices {verts}, triangles {tris}; index count not a multiple of 3: {triBad}; draw calls with an index >= vertex count: {idxBad}" );
		Console.WriteLine( $"render states {states} (billboard {bbStates}); main-pass declarations failing the attribute/property mirror check: {declBad}" );
		foreach ( var e in declExamples ) Console.WriteLine( $"  decl: {e}" );
		Print( "vertex size", vertexSizes );
		Print( "property format (main states)", propFormats );
		Print( "state header words", stateWords );
		Print( "first-state shader path", shaderPaths );
		Print( "state description", descriptions, 30 );
		Print( "string after the states", trailing );
		Print( "user string", userStrings, 30 );
		Print( "collision objects", collisionCounts );
		Print( "vertical billboards", billboardCounts );
		Print( "horizontal billboard", horizontal );
		Print( "geometry type hint", geomHints );
		Console.WriteLine( $"positions outside the header bounds by > 1 cm: {posOutside}, largest overshoot {F( maxOut )}" );
		Console.WriteLine( $"LOD 0 extent / header extent, smallest axis ratio: min {F( minFill )} ({minFillPath}); files with ratio < 0.9: {sizeVsBounds.Count( x => x.ratio < 0.9f )}" );
		foreach ( var (r, p) in sizeVsBounds.OrderBy( x => x.ratio ).Take( 5 ) ) Console.WriteLine( $"    {F( r )}  {p}" );
		Console.WriteLine( $"normals (byte*2-1): mean |len-1| {sumNormErr / Math.Max( 1, normCount ):F4}, max {F( maxNormErr )}; tangents max |len-1| {F( maxTanErr )}; max |n.t| {F( maxDot )}" );
		Console.WriteLine( $"normals with |len-1| > 0.05: {badNormals} of {normCount}; tangents with |len-1| > 0.05: {badTangents}" );
		Console.WriteLine( $"diffuse texcoords range {F( minUv )}..{F( maxUv )}" );
		Console.WriteLine( $"winding (geometric normal of a,b,c vs vertex normals): branch/other {windPos} agree, {windNeg} disagree; leaf (hint 1) {windPosLeaf} agree, {windNegLeaf} disagree" );
		Console.WriteLine( $"draw calls with LeafCardCorner: {cornerCalls}, with a non-zero corner: {cornerNonZero}, largest |corner| {F( maxCorner )}" );
		foreach ( var e in cornerExamples ) Console.WriteLine( $"  corner: {e}" );
		Console.WriteLine( $"draw calls with LodPosition: {lodPosCalls}, where LodPosition differs from Position: {lodPosDiffers}" );
		Console.WriteLine( $"texture references (main states): {texKinds.Values.Sum()} over {distinctTex.Count} distinct names" );
		Print( "texture layer used", texLayers );
		Print( "texture resolution", texKinds );
		foreach ( var m in missingTex ) Console.WriteLine( $"  missing: {m}" );
		foreach ( var e in oddExamples ) Console.WriteLine( $"  odd: {e}" );
		return treeFail + geoFail == 0 ? 0 : 1;
	}

	/// <summary>Front, side and top orthographic views of one LOD, Lambert-shaded with the decoded normals, z-buffered (visual check only).</summary>
	static void RenderPng( SrtGeometry g, int lod, string outPath )
	{
		const int size = 400;
		var rgba = new byte[size * 3 * size * 4];
		for ( var i = 0; i < rgba.Length; i += 4 ) { rgba[i] = rgba[i + 1] = rgba[i + 2] = 40; rgba[i + 3] = 255; }
		var centre = (g.BoundsMin + g.BoundsMax) / 2;
		var radius = MathF.Max( 0.01f, (g.BoundsMax - g.BoundsMin).Length() / 2 );
		var views = new (Func<Vector3, float> x, Func<Vector3, float> y, Func<Vector3, float> depth)[]
		{
			( v => v.X, v => v.Z, v => -v.Y ),
			( v => v.Y, v => v.Z, v => v.X ),
			( v => v.X, v => -v.Y, v => v.Z ),
		};
		var light = Vector3.Normalize( new Vector3( -0.4f, -0.7f, 0.6f ) );
		var parts = new List<(Vector3[] pos, Vector3[] nrm, int[] idx, (int, int, int) colour)>();
		foreach ( var dc in g.Lods[lod].DrawCalls )
		{
			var pos = g.ReadProperty( dc, SrtVertexProperty.Position )!.Select( v => new Vector3( v.X, v.Y, v.Z ) ).ToArray();
			var corner = g.ReadProperty( dc, SrtVertexProperty.LeafCardCorner );
			if ( corner != null ) for ( var i = 0; i < pos.Length; i++ ) pos[i] += new Vector3( 0, -corner[i].X, corner[i].Y );
			var nrm = g.ReadProperty( dc, SrtVertexProperty.Normal )!.Select( v => new Vector3( v.X, v.Y, v.Z ) * 2 - Vector3.One ).ToArray();
			var hint = g.ReadProperty( dc, SrtVertexProperty.GeometryTypeHint );
			var leaf = hint != null && hint[0].X > 0.5f;
			parts.Add( (pos, nrm, g.ReadIndices( dc ), leaf ? (110, 190, 90) : (200, 150, 110)) );
		}

		for ( var view = 0; view < 3; view++ )
		{
			var (fx, fy, fd) = views[view];
			var zbuf = new float[size * size];
			Array.Fill( zbuf, float.NegativeInfinity );
			foreach ( var (pos, nrm, idx, (cr, cg, cb)) in parts )
				for ( var t = 0; t + 2 < idx.Length; t += 3 )
				{
					var pts = new (float x, float y, float z)[3];
					for ( var k = 0; k < 3; k++ )
					{
						var p = pos[idx[t + k]] - centre;
						pts[k] = ((fx( p ) / radius * 0.5f + 0.5f) * (size - 1), (1 - (fy( p ) / radius * 0.5f + 0.5f)) * (size - 1), fd( p ));
					}
					var n = nrm[idx[t]] + nrm[idx[t + 1]] + nrm[idx[t + 2]];
					var shade = n.LengthSquared() < 1e-6f ? 0.5f : 0.3f + 0.7f * MathF.Abs( Vector3.Dot( Vector3.Normalize( n ), light ) );
					var minX = (int)MathF.Max( 0, MathF.Floor( MathF.Min( pts[0].x, MathF.Min( pts[1].x, pts[2].x ) ) ) );
					var maxX = (int)MathF.Min( size - 1, MathF.Ceiling( MathF.Max( pts[0].x, MathF.Max( pts[1].x, pts[2].x ) ) ) );
					var minY = (int)MathF.Max( 0, MathF.Floor( MathF.Min( pts[0].y, MathF.Min( pts[1].y, pts[2].y ) ) ) );
					var maxY = (int)MathF.Min( size - 1, MathF.Ceiling( MathF.Max( pts[0].y, MathF.Max( pts[1].y, pts[2].y ) ) ) );
					var area = (pts[1].x - pts[0].x) * (pts[2].y - pts[0].y) - (pts[2].x - pts[0].x) * (pts[1].y - pts[0].y);
					if ( MathF.Abs( area ) < 1e-6f ) continue;
					for ( var py = minY; py <= maxY; py++ )
						for ( var px = minX; px <= maxX; px++ )
						{
							var w0 = ((pts[1].x - px) * (pts[2].y - py) - (pts[2].x - px) * (pts[1].y - py)) / area;
							var w1 = ((pts[2].x - px) * (pts[0].y - py) - (pts[0].x - px) * (pts[2].y - py)) / area;
							var w2 = 1 - w0 - w1;
							if ( w0 < 0 || w1 < 0 || w2 < 0 ) continue;
							var z = w0 * pts[0].z + w1 * pts[1].z + w2 * pts[2].z;
							if ( z <= zbuf[py * size + px] ) continue;
							zbuf[py * size + px] = z;
							var o = (py * size * 3 + view * size + px) * 4;
							rgba[o] = (byte)(cr * shade); rgba[o + 1] = (byte)(cg * shade); rgba[o + 2] = (byte)(cb * shade);
						}
				}
		}
		File.WriteAllBytes( outPath, TextureDebug.EncodePng( rgba, size * 3, size ) );
	}

	static string Short( string s ) => s.Length > 40 ? "..." + s[^37..] : s;

	static void Print( string title, Dictionary<string, int> d, int max = 40 )
	{
		Console.WriteLine( $"{title}:" );
		foreach ( var (k, n) in d.OrderByDescending( x => x.Value ).ThenBy( x => x.Key ).Take( max ) ) Console.WriteLine( $"  {n,8}  {k}" );
		if ( d.Count > max ) Console.WriteLine( $"  ... {d.Count - max} more" );
	}

	// Tw3.Tool srt-mesh <path> [lod] [obj] [png] [raw] - summary of one .srt; "obj" / "png" also write %TEMP%\srt_obj\<name>_lod<n>.obj / .png
	// (visual checks only, never for the repo); "raw" prints the undecoded render state bytes.
	public static int Mesh( string[] args )
	{
		if ( args.Length < 2 ) { Console.Error.WriteLine( "usage: srt-mesh <path.srt> [lod] [obj] [png] [raw]" ); return 2; }
		using var index = BundleIndex.Open( Bundles );
		var path = args[1].Replace( '\\', '/' ).ToLowerInvariant();
		var lodArg = args.Length > 2 && int.TryParse( args[2], out var l ) ? l : 0;
		var writeObj = args.Contains( "obj" );
		var t = SrtTree.Parse( index.Read( path ) );
		var g = SrtGeometry.Parse( t );
		using var cache = TextureCache.Open( TextureCachePath );
		var xbmByName = NameTable( index, cache );

		Console.WriteLine( $"{path}: {t.Signature}, blob {g.BlobSize} bytes" );
		Console.WriteLine( $"bounds ({F( g.BoundsMin.X )}, {F( g.BoundsMin.Y )}, {F( g.BoundsMin.Z )}) .. ({F( g.BoundsMax.X )}, {F( g.BoundsMax.Y )}, {F( g.BoundsMax.Z )})" );
		Console.WriteLine( $"LOD enabled {g.LodEnabled}, distances {string.Join( ", ", g.LodDistances.Select( F ) )}" );
		Console.WriteLine( $"strings ({g.Strings.Count}): {string.Join( " | ", g.Strings.Select( ( s, i ) => $"{i}:'{s}'" ) )}" );
		Console.WriteLine( $"user strings: {string.Join( " | ", g.UserStrings.Select( s => $"'{s}'" ) )}; after states: '{g.TrailingString}'" );
		foreach ( var c in g.CollisionObjects ) Console.WriteLine( $"collision '{c.UserString}' {c.Center1} {c.Center2} r {F( c.Radius )}" );
		var vb = g.VerticalBillboards;
		Console.WriteLine( $"vertical billboards: {vb.TexCoords.Length}, width {F( vb.Width )}, top {F( vb.TopPos )}, bottom {F( vb.BottomPos )}, cutout {vb.CutoutVertices.Length} vertices {vb.CutoutIndices.Length} indices" );
		for ( var i = 0; i < vb.TexCoords.Length; i++ ) Console.WriteLine( $"  bb {i}: uv {vb.TexCoords[i]} rotated {vb.Rotated[i]}" );
		Console.WriteLine( $"horizontal billboard: {(g.HorizontalBillboard.Present ? "present" : "absent")} uv {string.Join( " ", g.HorizontalBillboard.TexCoords )} pos {string.Join( " ", g.HorizontalBillboard.Positions )}" );
		Console.WriteLine( $"render states: {g.RenderStates.Count} ({g.RenderStates3dCount} per pass + 2 billboard)" );
		for ( var i = 0; i < g.RenderStates.Count; i++ )
		{
			var s = g.RenderStates[i];
			Console.WriteLine( $"  state {i} @0x{s.Offset:X}: words {s.Word0},{s.Word1} vertex {s.VertexSize} B, description '{s.Description}'" );
			for ( var k = 0; k < 8; k++ )
				if ( s.Textures[k].Length > 0 )
				{
					var (kind, p) = ResolveTexture( cache, xbmByName, path, s.Textures[k] );
					Console.WriteLine( $"    {SrtRenderState.TextureLayerNames[k],-13} {s.Textures[k]} -> {p ?? "?"} ({kind})" );
				}
			if ( i < g.RenderStates3dCount )
			{
				var err = SrtGeometry.CheckDeclaration( s );
				if ( err != null ) Console.WriteLine( $"    DECL PROBLEM: {err}" );
				for ( var p = 0; p < s.Properties.Length; p++ )
				{
					var d = s.Properties[p];
					if ( !d.IsPresent ) continue;
					var comps = Enumerable.Range( 0, 4 ).Where( k => d.Attributes[k] != 0xFF ).Select( k => $"a{d.Attributes[k]}.{"xyzw"[d.AttributeComponents[k]]}@{d.Offsets[k]}" );
					Console.WriteLine( $"    {(SrtVertexProperty)p,-26} {d.Format,-5} {string.Join( " ", comps )}" );
				}
				if ( args.Contains( "raw" ) )
					Console.WriteLine( "    raw 0x48..0xED: " + Convert.ToHexString( s.Raw, 0x48, 0xED - 0x48 ) );
			}
		}

		for ( var li = 0; li < g.Lods.Count; li++ )
		{
			Console.WriteLine( $"LOD {li}: {g.Lods[li].DrawCalls.Count} draw calls" );
			foreach ( var dc in g.Lods[li].DrawCalls )
			{
				Console.WriteLine( $"  dc state {dc.RenderStateIndex}: {dc.VertexCount} vertices, {dc.IndexCount} indices{(dc.Indices32 ? " (32-bit)" : "")}, diffuse '{g.StateOf( dc ).Textures[0]}'" );
				if ( li != lodArg ) continue;
				for ( var p = 0; p < (int)SrtVertexProperty.Count; p++ )
				{
					var v = g.ReadProperty( dc, (SrtVertexProperty)p );
					if ( v == null ) continue;
					var mn = v.Aggregate( new Vector4( 1e9f ), Vector4.Min );
					var mx = v.Aggregate( new Vector4( -1e9f ), Vector4.Max );
					Console.WriteLine( $"    {(SrtVertexProperty)p,-26} min {mn}  max {mx}  v0 {v[0]}" );
				}
			}
		}

		if ( args.Contains( "png" ) && lodArg < g.Lods.Count )
		{
			var dir = Path.Combine( Path.GetTempPath(), "srt_obj" );
			Directory.CreateDirectory( dir );
			var file = Path.Combine( dir, $"{Path.GetFileNameWithoutExtension( path )}_lod{lodArg}.png" );
			RenderPng( g, lodArg, file );
			Console.WriteLine( $"wrote {file} (front looking +Y, side looking -X, top looking -Z; colour per draw call, branch = warm, leaf = green)" );
		}

		if ( writeObj && lodArg < g.Lods.Count )
		{
			var dir = Path.Combine( Path.GetTempPath(), "srt_obj" );
			Directory.CreateDirectory( dir );
			var file = Path.Combine( dir, $"{Path.GetFileNameWithoutExtension( path )}_lod{lodArg}.obj" );
			var sb = new StringBuilder();
			var baseIndex = 1;
			var ci = 0;
			foreach ( var dc in g.Lods[lodArg].DrawCalls )
			{
				var pos = g.ReadProperty( dc, SrtVertexProperty.Position )!;
				var uv = g.ReadProperty( dc, SrtVertexProperty.DiffuseTexCoords );
				var corner = g.ReadProperty( dc, SrtVertexProperty.LeafCardCorner );
				sb.AppendLine( $"o dc{ci++}_{Path.GetFileNameWithoutExtension( g.StateOf( dc ).Textures[0] )}" );
				for ( var v = 0; v < pos.Length; v++ )
				{
					// Leaf cards: position is the card centre and LeafCardCorner the corner offset. For the OBJ the corner is applied
					// as (0, x, y) in the tree's X/Y/Z, i.e. the card faces +X; a visual stand-in only (the game turns cards to the camera).
					var p = new Vector3( pos[v].X, pos[v].Y, pos[v].Z );
					if ( corner != null ) p += new Vector3( 0, -corner[v].X, corner[v].Y );
					sb.AppendLine( FormattableString.Invariant( $"v {p.X} {p.Z} {-p.Y}" ) );
					if ( uv != null ) sb.AppendLine( FormattableString.Invariant( $"vt {uv[v].X} {1 - uv[v].Y}" ) );
				}
				var idx = g.ReadIndices( dc );
				for ( var i = 0; i + 2 < idx.Length; i += 3 )
				{
					int a = idx[i] + baseIndex, b = idx[i + 1] + baseIndex, c = idx[i + 2] + baseIndex;
					sb.AppendLine( uv != null ? $"f {a}/{a} {b}/{b} {c}/{c}" : $"f {a} {b} {c}" );
				}
				baseIndex += pos.Length;
			}
			File.WriteAllText( file, sb.ToString() );
			Console.WriteLine( $"wrote {file} (Y-up OBJ: obj = (x, z, -y))" );
		}
		return 0;
	}
}
