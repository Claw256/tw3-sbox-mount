using System.Numerics;
using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline checks of <c>.w2rig</c> files: structure of every rig, and agreement between rig bind poses and the inverse bind matrices stored in skinned meshes.</summary>
static class RigProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool rig-sweep
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );
		var problems = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		void Problem( string key, string path ) { problems[key] = problems.GetValueOrDefault( key ) + 1; examples.TryAdd( key, path ); }

		int files = 0, bones = 0;
		float worstQuat = 0, worstScale = 0, worstW = 0;
		var maxBones = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			W2Rig rig;
			try { rig = W2Rig.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { Problem( "parse: " + ex.Message, path ); continue; }

			bones += rig.BoneNames.Count;
			maxBones = Math.Max( maxBones, rig.BoneNames.Count );
			if ( rig.BoneNames.Count == 0 ) Problem( "no bones", path );
			if ( rig.Parents.Count > 0 && rig.Parents[0] != -1 ) Problem( "first bone is not a root", path );
			for ( var i = 0; i < rig.Parents.Count; i++ )
			{
				if ( rig.Parents[i] >= i ) Problem( "parent does not precede its child", path );
				if ( rig.Parents[i] < -1 ) Problem( "parent index below -1", path );
				var t = rig.LocalBind[i];
				worstQuat = Math.Max( worstQuat, Math.Abs( t.Rotation.Length() - 1 ) );
				worstScale = Math.Max( worstScale, Math.Max( Math.Abs( t.Scale.X - 1 ), Math.Max( Math.Abs( t.Scale.Y - 1 ), Math.Abs( t.Scale.Z - 1 ) ) ) );
				if ( !float.IsFinite( t.Translation.X + t.Translation.Y + t.Translation.Z + t.Rotation.X + t.Rotation.W ) ) Problem( "non-finite bind transform", path );
			}

			if ( rig.BoneNames.Distinct().Count() != rig.BoneNames.Count ) Problem( "duplicate bone names", path );
		}

		Console.WriteLine( $"{files} rigs, {bones} bones (largest {maxBones}); worst |quaternion length - 1| {worstQuat:G3}; worst |scale - 1| {worstScale:G3}" );
		foreach ( var (k, n) in problems.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,6}  {k}   e.g. {examples[k]}" );
		return problems.Count == 0 ? 0 : 1;
	}

	// Tw3.Tool rig-match [max meshes]: for each skinned mesh, find the rigs that contain all of its bone names and compare the mesh's inverse bind
	// matrices with the inverse of the rig's model-space bind pose.
	public static int Match( int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var rigs = new List<(string path, W2Rig rig, Matrix4x4[] model, Dictionary<string, int> byName)>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var rig = W2Rig.Parse( entry.Bundle.Read( entry ) );
				var byName = new Dictionary<string, int>();
				for ( var i = 0; i < rig.BoneNames.Count; i++ ) byName.TryAdd( rig.BoneNames[i], i );
				rigs.Add( (path, rig, rig.ModelBind(), byName) );
			}
			catch { }
		}

		int meshes = 0, noRig = 0, matched = 0, partial = 0;
		double worstOverall = 0;
		var samples = new List<string>();
		var partialKinds = new Dictionary<string, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2mesh", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && meshes >= max ) break;
			W2Mesh mesh;
			try { mesh = W2Mesh.Parse( entry.Bundle.Read( entry ) ); }
			catch { continue; }
			if ( !mesh.IsSkinned || mesh.BoneNames.Count == 0 ) continue;
			meshes++;

			// Prefer the rig sharing the longest path prefix among those containing all bone names.
			var candidates = rigs.Where( r => mesh.BoneNames.All( n => r.byName.ContainsKey( n ) ) ).ToList();
			if ( candidates.Count == 0 ) { noRig++; continue; }

			var best = double.MaxValue;
			string bestRig = "";
			foreach ( var r in candidates )
			{
				double worst = 0;
				for ( var b = 0; b < mesh.BoneNames.Count; b++ )
				{
					var model = r.model[r.byName[mesh.BoneNames[b]]];
					if ( !Matrix4x4.Invert( model, out var inverse ) ) { worst = double.MaxValue; break; }
					// Compare where both matrices send a point 1 m along each axis from the bone, so rotation and translation errors both show.
					foreach ( var p in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ } )
						worst = Math.Max( worst, ( Vector3.Transform( p, inverse ) - Vector3.Transform( p, mesh.InverseBind[b] ) ).Length() );
				}

				if ( worst < best ) { best = worst; bestRig = r.path; }
			}

			worstOverall = Math.Max( worstOverall, best );
			if ( best < 0.01 ) matched++;
			else { partial++; var kind = path.Contains( "/heads/" ) ? "heads/beards" : path.Contains( "/monsters/" ) ? "monsters" : path.Contains( "/animals/" ) ? "animals" : "other"; partialKinds[kind] = partialKinds.GetValueOrDefault( kind ) + 1; if ( kind == "other" && samples.Count < 8 ) samples.Add( $"{path}: best rig {bestRig} off by {best:F3}" ); }
		}

		Console.WriteLine( $"{meshes} skinned meshes with bones: {matched} match a rig's bind pose within 1 cm, {partial} do not, {noRig} have no rig containing all their bone names" );
		Console.WriteLine( "  mismatches by kind: " + string.Join( ", ", partialKinds.Select( x => $"{x.Key}={x.Value}" ) ) );
		foreach ( var s in samples ) Console.WriteLine( "  " + s );
		return 0;
	}
}
