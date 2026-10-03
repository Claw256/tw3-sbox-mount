using System.Numerics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline checks of the skeleton the mount builds for skinned meshes (<see cref="RigLibrary"/> and <see cref="SkeletonAxes"/>).</summary>
static class SkelCheck
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-list [path filter] [max sets]: path, animation count, bone count of the first animation, and the rig chosen for it.
	public static int AnimList( string filter, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var library = new RigLibrary( index );
		var shown = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) && f.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( shown++ >= max ) break;
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var first = set.Animations.FirstOrDefault( a => a.BoneCount > 0 );
			if ( first is null ) { Console.WriteLine( $"{path}: {set.Animations.Count} animations, none with data" ); continue; }
			var frames = first.Decode( n => index.Read( $"{path}.{n}.buffer" ) );
			var frame0 = Enumerable.Range( 0, frames.BoneCount ).Select( b => frames.Sample( b, 0 ) ).ToArray();
			var pick = library.PickForAnimation( frame0 );
			Console.WriteLine( $"{path}: {set.Animations.Count} animations, {first.BoneCount} bones, {first.FramesPerSecond} fps, first '{first.Name}' {first.Duration:F2}s; rig {pick.Path ?? "none"} score {pick.Score:F2} ({pick.Candidates} candidates)" );
		}

		return 0;
	}

	// Tw3.Tool skel-check [max meshes]: for every skinned mesh with bones, builds the plan and checks index validity, the bone limit of 8-bit indices,
	// the match of the bind pose with the mesh's inverse binds, and the RED to engine conversion against a full matrix conjugation.
	public static int Run( int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var library = new RigLibrary( index );
		Console.WriteLine( $"{library.Count} rigs" );

		// Row-vector matrix of (x, y, z) -> (y, -x, z): rows are the images of the basis vectors.
		var c = new Matrix4x4( 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 );
		Matrix4x4.Invert( c, out var cInverse );

		int meshes = 0, bad = 0, matched = 0, withExtra = 0, overLimit = 0, noRig = 0, badOrder = 0;
		double worstAxes = 0, worstDeviationMatched = 0; long axesBones = 0, axesOver = 0;
		var maxBones = 0;
		var samples = new List<string>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && meshes >= max ) break;
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			if ( !mesh.IsSkinned || mesh.BoneNames.Count == 0 ) continue;
			meshes++;

			var plan = library.Build( mesh );
			maxBones = Math.Max( maxBones, plan.Names.Length );
			if ( plan.Names.Length > 256 ) overLimit++;
			if ( plan.RigPath is null ) noRig++;
			if ( plan.ExtraBones > 0 ) withExtra++;
			if ( plan.Deviation < 0.01 && plan.ExtraBones == 0 ) { matched++; worstDeviationMatched = Math.Max( worstDeviationMatched, plan.Deviation ); }

			var ok = plan.MeshBoneToBone.All( b => b >= 0 && b < plan.Names.Length ) && plan.Names.Distinct().Count() == plan.Names.Length;
			for ( var i = 0; i < plan.Parents.Length; i++ )
				if ( plan.Parents[i] >= i ) { badOrder++; ok = false; break; }

			for ( var i = 0; i < plan.Names.Length; i++ )
			{
				SkeletonAxes.ToEngine( plan.ModelBind[i], out var position, out var rotation );
				var expected = cInverse * plan.ModelBind[i] * c;
				var rebuilt = Matrix4x4.CreateFromQuaternion( rotation ) * Matrix4x4.CreateTranslation( position );
				// Compare rotation parts after removing the (about 1 %) scale, and translations directly.
				var e = new Vector3( expected.M11, expected.M12, expected.M13 );
				var s = e.Length();
				double d = Math.Abs( expected.M41 - rebuilt.M41 ) + Math.Abs( expected.M42 - rebuilt.M42 ) + Math.Abs( expected.M43 - rebuilt.M43 );
				foreach ( (float a, float b) in new[] { (expected.M11, rebuilt.M11), (expected.M12, rebuilt.M12), (expected.M13, rebuilt.M13), (expected.M21, rebuilt.M21), (expected.M22, rebuilt.M22), (expected.M23, rebuilt.M23), (expected.M31, rebuilt.M31), (expected.M32, rebuilt.M32), (expected.M33, rebuilt.M33) } )
					d = Math.Max( d, Math.Abs( a / s - b ) );
				worstAxes = Math.Max( worstAxes, d ); axesBones++; if ( d > 1e-3 ) axesOver++;
			}

			if ( !ok ) { bad++; if ( samples.Count < 5 ) samples.Add( path ); }
		}

		Console.WriteLine( $"{meshes} skinned meshes with bones: {matched} reproduce their inverse binds from the rig alone (worst {worstDeviationMatched:F5} m), {withExtra} need extra bones, {noRig} have no rig bone at all, {bad} invalid plans, {badOrder} parent-order violations" );
		Console.WriteLine( $"  largest skeleton {maxBones} bones, {overLimit} over 256; RED to engine conversion vs matrix conjugation: worst difference {worstAxes:E2}, {axesOver} of {axesBones} bones differ by more than 1e-3" );
		foreach ( var s in samples ) Console.WriteLine( "  invalid: " + s );
		return 0;
	}
}

static class SkelCheckMesh
{
	// Tw3.Tool skel-mesh <mesh path>: the rig chosen for one skinned mesh and its first bones' model-space bind positions (metres, RED).
	public static int Run( string meshPath )
	{
		using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
		var library = new RigLibrary( index );
		var mesh = W2Mesh.Parse( index.Read( meshPath ) );
		var plan = library.Build( mesh );
		Console.WriteLine( $"{meshPath}: rig {plan.RigPath} deviation {plan.Deviation:F4} bones {plan.Names.Length} extra {plan.ExtraBones}" );
		for ( var i = 0; i < Math.Min( plan.Names.Length, 14 ); i++ )
			Console.WriteLine( $"  {i} {plan.Names[i]} parent {plan.Parents[i]} at {plan.ModelBind[i].Translation}" );
		return 0;
	}
}

static class RigDump
{
	// Tw3.Tool rig-dump <rig path> [name filter]: model-space bind position and local bind of the matching bones.
	public static int Run( string path, string filter )
	{
		using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
		var rig = W2Rig.Parse( index.Read( path ) );
		var model = rig.ModelBind();
		for ( var i = 0; i < rig.BoneNames.Count; i++ )
			if ( filter == "" || rig.BoneNames[i].Contains( filter, StringComparison.OrdinalIgnoreCase ) )
				Console.WriteLine( $"{i} {rig.BoneNames[i]} parent {rig.Parents[i]} model {model[i].Translation} local {rig.LocalBind[i].Translation} rot {rig.LocalBind[i].Rotation}" );
		return 0;
	}
}

static class AnimPose
{
	// Tw3.Tool anim-pose <set path> <animation> [time] [bone filter]: composes the pose of the rig chosen for the set in RED space (metres) and prints some bones.
	public static int Run( string setPath, string animation, float time, string filter )
	{
		using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
		var library = new RigLibrary( index );
		var set = W2Anims.Parse( index.Read( setPath ) );
		var anim = set.Animations.First( a => a.Name == animation );
		var data = anim.Decode( n => index.Read( $"{setPath}.{n}.buffer" ) );
		var frame0 = Enumerable.Range( 0, data.BoneCount ).Select( b => data.Sample( b, 0 ) ).ToArray();
		var pick = library.PickForAnimation( frame0 );
		var rig = pick.Rig!;
		var bind = rig.ModelBind();
		var world = new Matrix4x4[rig.BoneNames.Count];
		var done = new bool[world.Length];
		Matrix4x4 Resolve( int i )
		{
			if ( done[i] ) return world[i];
			var f = data.Sample( i, time );
			// The root bone's own track carries a 180 degree turn about (0, 1, 1) that makes everything under it lie down; keep the root at its bind pose.
			var useTrack = rig.Parents[i] >= 0 || Environment.GetEnvironmentVariable( "TW3_KEEP_ROOT" ) == "1";
			var q = useTrack && data.Orientations[i].Values.Length > 0 ? f.Rotation : rig.LocalBind[i].Rotation;
			var t = useTrack && data.Positions[i].Values.Length > 0 ? f.Translation : rig.LocalBind[i].Translation;
			var local = Matrix4x4.CreateFromQuaternion( q ) * Matrix4x4.CreateTranslation( t );
			world[i] = rig.Parents[i] >= 0 ? local * Resolve( rig.Parents[i] ) : local;
			done[i] = true;
			return world[i];
		}

		Console.WriteLine( $"{setPath} {animation} t={time}: rig {pick.Path}" );
		for ( var i = 0; i < 12; i++ )
			Console.WriteLine( $"  track {i} {rig.BoneNames[i]}: pos keys {data.Positions[i].Values.Length} {(data.Positions[i].Values.Length > 0 ? data.Positions[i].Values[0].ToString() : "")} rot keys {data.Orientations[i].Values.Length} {(data.Orientations[i].Values.Length > 0 ? data.Orientations[i].Values[0].ToString() : "")} | bind local pos {rig.LocalBind[i].Translation} rot {rig.LocalBind[i].Rotation}" );
		for ( var i = 0; i < world.Length; i++ )
		{
			Resolve( i );
			if ( filter == "" ? rig.BoneNames[i] is "pelvis" or "torso3" or "head" or "l_thigh" or "l_foot" or "r_foot" or "l_hand" or "r_hand" or "Root" or "Trajectory" or "Reference" : rig.BoneNames[i].Contains( filter ) )
				Console.WriteLine( $"  {rig.BoneNames[i],-12} animated {world[i].Translation}   bind {bind[i].Translation}" );
		}

		return 0;
	}
}

static class SkinStick
{
	// Tw3.Tool skin-stick <rig path> <mesh path>...: for each skinned mesh, the share of vertex weight that sits on bones the rig does not have (those vertices cannot follow an animation that drives the rig).
	public static int Run( string rigPath, string[] meshes )
	{
		using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
		var rig = W2Rig.Parse( index.Read( rigPath ) );
		var names = new HashSet<string>( rig.BoneNames );
		var library = new RigLibrary( index );
		// An argument ending in '/' is a path prefix: every skinned mesh under it, and only those with stuck vertices are listed.
		var quiet = meshes.Length == 1 && meshes[0].EndsWith( '/' );
		if ( quiet )
			meshes = index.Files.Keys.Where( k => k.StartsWith( meshes[0], StringComparison.OrdinalIgnoreCase ) && k.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ).ToArray();

		int checkedMeshes = 0, withStuck = 0;
		foreach ( var path in meshes )
		{
			W2Mesh mesh;
			byte[] buffer;
			try
			{
				mesh = W2Mesh.Parse( index.Read( path ) );
				if ( !mesh.IsSkinned || mesh.BoneNames.Count == 0 || mesh.BufferPath( path ) is not { } bufferPath ) continue;
				buffer = index.Read( bufferPath );
			}
			catch ( Exception ) { continue; }
			double total = 0, missing = 0;
			long vertices = 0, stuck = 0;
			var missingNames = new Dictionary<string, double>();
			foreach ( var chunk in mesh.Chunks.Where( c => c.IsSkinned && !c.IsShadowOnly && c.VertexCount > 0 ) )
			{
				var g = mesh.Decode( chunk, buffer );
				var plan = library.Build( mesh );
				var moves = new bool[plan.Names.Length];
				for ( var i = 0; i < moves.Length; i++ ) { for ( var a = i; a >= 0; a = plan.Parents[a] ) if ( names.Contains( plan.Names[a] ) ) { moves[i] = true; break; } }
				for ( var v = 0; v < chunk.VertexCount; v++ )
				{
					double w = 0, m = 0;
					for ( var k = 0; k < 4; k++ )
					{
						var weight = g.BoneWeights![v * 4 + k];
						if ( weight <= 0 ) continue;
						w += weight;
						var id = g.BoneIndices![v * 4 + k];
						var name = id < mesh.BoneNames.Count ? mesh.BoneNames[id] : "?";
						if ( id >= plan.MeshBoneToBone.Length || !moves[plan.MeshBoneToBone[id]] ) { m += weight; missingNames[name] = missingNames.GetValueOrDefault( name ) + weight; }
					}

					vertices++;
					total += w; missing += m;
					if ( m > 0.5 * w ) stuck++;
				}
			}

			checkedMeshes++;
			if ( stuck > 0 ) withStuck++;
			if ( quiet && stuck == 0 ) continue;
			Console.WriteLine( $"{path}: {vertices} vertices, {missing / Math.Max( total, 1e-9 ):P1} of the weight is on bones missing from the rig, {stuck} vertices mostly stuck; missing bones by weight: {string.Join( ", ", missingNames.OrderByDescending( x => x.Value ).Take( 8 ).Select( x => $"{x.Key} {x.Value:F0}" ) )}" );
		}

		Console.WriteLine( $"{checkedMeshes} skinned meshes checked, {withStuck} have vertices mostly on bones the rig lacks" );
		return 0;
	}
}

static class RigFind
{
	// Tw3.Tool rig-find <bone name>: the rigs that contain a bone with exactly that name.
	public static int Run( string bone )
	{
		using var index = BundleIndex.Open( @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles" );
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var rig = W2Rig.Parse( entry.Bundle.Read( entry ) );
				if ( rig.BoneNames.Contains( bone ) ) Console.WriteLine( $"{path}: {rig.BoneNames.Count} bones" );
			}
			catch ( InvalidDataException ) { }
		}

		return 0;
	}
}
