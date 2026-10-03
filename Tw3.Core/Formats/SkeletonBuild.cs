using Tw3.Archive;

namespace Tw3.Formats;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// The skeleton a skinned mesh is drawn with: the bones of the best-fitting <c>.w2rig</c> that the mesh uses (plus their ancestors, in rig order, so a parent always comes before its children),
/// followed by any mesh bone the rig lacks (parentless, bind pose taken from the mesh's inverse bind matrix). Matrices are RED space (metres, row-vector convention).
/// </summary>
public sealed class SkeletonPlan
{
	public required string[] Names { get; init; }
	public required int[] Parents { get; init; }
	/// <summary>Model-space bind pose per bone.</summary>
	public required Matrix4x4[] ModelBind { get; init; }
	/// <summary>For each entry of the mesh's bone list: the index of its bone here (names repeated in a mesh share one bone).</summary>
	public required int[] MeshBoneToBone { get; init; }
	public string? RigPath { get; init; }
	/// <summary>Mesh bones that the rig did not have.</summary>
	public int ExtraBones { get; init; }
	/// <summary>Largest distance (metres) between the mesh's inverse bind matrices and the inverse of this skeleton's bind pose, measured at the origin and one metre along each axis.</summary>
	public double Deviation { get; init; }
}

/// <summary>Finds the rig for a skinned mesh by bone names and by how well the rig's bind pose reproduces the mesh's inverse bind matrices, and builds the <see cref="SkeletonPlan"/>.</summary>
public sealed class RigLibrary
{
	readonly record struct Entry( string Path, W2Rig Rig, Matrix4x4[] ModelBind, Dictionary<string, int> ByName );

	readonly List<Entry> _rigs = new();

	/// <summary>Parses every <c>.w2rig</c> of the index (417 small files).</summary>
	public RigLibrary( BundleIndex index )
	{
		foreach ( var (path, file) in index.Files )
		{
			if ( !path.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) )
				continue;

			try
			{
				var rig = W2Rig.Parse( file.Bundle.Read( file ) );
				var byName = new Dictionary<string, int>();
				for ( var i = 0; i < rig.BoneNames.Count; i++ )
					byName.TryAdd( rig.BoneNames[i], i );

				_rigs.Add( new Entry( path, rig, rig.ModelBind(), byName ) );
			}
			catch ( InvalidDataException )
			{
			}
		}
	}

	public int Count => _rigs.Count;

	/// <summary>Distance between where the mesh's inverse bind and the inverse of <paramref name="bind"/> send the origin and the three unit axis points.</summary>
	public static double Distance( Matrix4x4 meshInverseBind, Matrix4x4 bind )
	{
		if ( !Matrix4x4.Invert( bind, out var inverse ) || !float.IsFinite( inverse.M11 ) )
			return double.MaxValue;

		double worst = 0;
		foreach ( var p in new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ } )
			worst = Math.Max( worst, (Vector3.Transform( p, inverse ) - Vector3.Transform( p, meshInverseBind )).Length() );

		return double.IsNaN( worst ) ? double.MaxValue : worst;
	}

	/// <summary>The rig with the same bone count as an animation whose single-key bones best agree with the rig's local bind translations (an animation set names no rig). Score is the fraction of bones within 2 cm.</summary>
	public (string? Path, W2Rig? Rig, double Score, int Candidates) PickForAnimation( BoneFrame[] frame0 )
	{
		(string? Path, W2Rig? Rig, double Score, int Candidates) best = (null, null, -1, 0);
		foreach ( var r in _rigs.Where( r => r.Rig.BoneNames.Count == frame0.Length ) )
		{
			best.Candidates++;
			var close = 0;
			for ( var b = 0; b < frame0.Length; b++ )
				if ( (frame0[b].Translation - r.Rig.LocalBind[b].Translation).Length() < 0.02f )
					close++;

			// Rigs of the same family often share a bind pose; the character base rig is the canonical one, so it wins near-ties.
			var score = frame0.Length == 0 ? 0 : close / (double)frame0.Length + (r.Path.Contains( "/base_entities/", StringComparison.OrdinalIgnoreCase ) ? 0.002 : 0);
			if ( score > best.Score )
				best = (r.Path, r.Rig, score, best.Candidates);
		}

		return best;
	}

	/// <summary>Chooses the primary rig: the one covering the most of the mesh's bones (so names match the animation rigs), then those whose bind pose reproduces the covered bones within 1 cm, then the smallest deviation.</summary>
	public SkeletonPlan Build( W2Mesh mesh )
	{
		var best = (Entry: default( Entry ), Deviation: double.MaxValue, Covered: -1, Good: false, Found: false);
		foreach ( var r in _rigs )
		{
			var covered = 0;
			double worst = 0;
			for ( var b = 0; b < mesh.BoneNames.Count; b++ )
			{
				if ( !r.ByName.TryGetValue( mesh.BoneNames[b], out var bone ) )
					continue;

				covered++;
				worst = Math.Max( worst, Distance( mesh.InverseBind[b], r.ModelBind[bone] ) );
			}

			var good = worst < 0.01;
			var better = !best.Found
				|| covered > best.Covered
				|| (covered == best.Covered && ((good && !best.Good) || (good == best.Good && worst < best.Deviation)));
			if ( better )
				best = (r, worst, covered, good, true);
		}

		return best.Found && best.Covered > 0 ? Plan( mesh, best.Entry.Path, best.Entry.Rig, best.Entry.ModelBind, best.Entry.ByName, best.Deviation ) : Plan( mesh, null, null, Array.Empty<Matrix4x4>(), new Dictionary<string, int>(), 0 );
	}

	SkeletonPlan Plan( W2Mesh mesh, string? rigPath, W2Rig? rig, Matrix4x4[] rigBind, Dictionary<string, int> byName, double deviation )
	{
		// The rig bones the mesh uses, closed over their ancestors.
		var wanted = new SortedSet<int>();
		foreach ( var name in mesh.BoneNames )
		{
			if ( rig is null || !byName.TryGetValue( name, out var bone ) )
				continue;

			for ( var b = bone; b >= 0 && wanted.Add( b ); b = rig.Parents[b] )
			{
			}
		}

		var names = new List<string>();
		var parents = new List<int>();
		var bind = new List<Matrix4x4>();
		var newIndex = new Dictionary<int, int>();
		// Rig order is not always parent-first, so emit each bone after its ancestors.
		void Emit( int b )
		{
			if ( newIndex.ContainsKey( b ) )
				return;

			if ( rig!.Parents[b] >= 0 )
				Emit( rig.Parents[b] );

			newIndex[b] = names.Count;
			names.Add( rig.BoneNames[b] );
			parents.Add( rig.Parents[b] >= 0 ? newIndex[rig.Parents[b]] : -1 );
			bind.Add( rigBind[b] );
		}

		foreach ( var b in wanted )
			Emit( b );

		// Mesh bones the primary rig lacks (facial, accessory and physics bones). Their hierarchy comes from the other rig that covers most of them, so they hang off
		// the body bones (head, torso3, ...) and follow an animation instead of staying behind as parentless roots.
		var missing = mesh.BoneNames.Where( n => rig is null || !byName.ContainsKey( n ) ).Distinct().ToList();
		// Greedy cover: the rig covering most of the missing names first, then the one covering most of what is still missing, and so on.
		var secondaries = new List<Entry>();
		var stillMissing = new HashSet<string>( missing );
		while ( stillMissing.Count > 0 )
		{
			Entry? pick = null;
			var bestCovered = 0;
			foreach ( var r in _rigs )
			{
				var covered = stillMissing.Count( n => r.ByName.ContainsKey( n ) );
				if ( covered > bestCovered ) { bestCovered = covered; pick = r; }
			}

			if ( pick is not { } chosen )
				break;

			secondaries.Add( chosen );
			stillMissing.RemoveWhere( n => chosen.ByName.ContainsKey( n ) );
		}

		var primaryCount = names.Count;
		var orphans = new List<int>();

		var meshIndexOf = new Dictionary<string, int>();
		for ( var b = 0; b < mesh.BoneNames.Count; b++ )
			meshIndexOf.TryAdd( mesh.BoneNames[b], b );

		var added = new HashSet<string>();
		int AddMissing( string name, int depth )
		{
			var known = names.IndexOf( name );
			if ( known >= 0 )
				return known;

			var parent = -1;
			Matrix4x4? model = null;
			if ( secondaries.FirstOrDefault( x => x.ByName.ContainsKey( name ) ) is { Rig: not null } s && s.ByName.TryGetValue( name, out var at ) )
			{
				if ( s.Rig.Parents[at] >= 0 && depth < 64 )
					parent = AddMissing( s.Rig.BoneNames[s.Rig.Parents[at]], depth + 1 );

				model = s.ModelBind[at];
			}

			// The mesh's own inverse bind is the truest bind pose for a bone it carries.
			if ( meshIndexOf.TryGetValue( name, out var meshBone ) && Matrix4x4.Invert( mesh.InverseBind[meshBone], out var fromMesh ) )
				model = fromMesh;

			names.Add( name );
			parents.Add( parent );
			bind.Add( model ?? Matrix4x4.Identity );
			added.Add( name );
			if ( model is null || !secondaries.Any( x => x.ByName.ContainsKey( name ) ) ) orphans.Add( names.Count - 1 );
			return names.Count - 1;
		}

		var meshToBone = new int[mesh.BoneNames.Count];
		for ( var b = 0; b < meshToBone.Length; b++ )
		{
			var name = mesh.BoneNames[b];
			if ( rig is not null && byName.TryGetValue( name, out var rigBone ) )
			{
				meshToBone[b] = newIndex[rigBone];
			}
			else
			{
				meshToBone[b] = AddMissing( name, 0 );
			}
		}

		// Skinning is animated pose * inverse of the model's bind pose, so a bone the mesh carries must have exactly the bind pose its inverse bind implies (the first entry of a repeated name wins);
		// a rig only supplies the hierarchy and the bind of bones the mesh does not carry.
		var fixedBind = new HashSet<int>();
		for ( var b = 0; b < meshToBone.Length; b++ )
			if ( fixedBind.Add( meshToBone[b] ) && Matrix4x4.Invert( mesh.InverseBind[b], out var fromMesh ) && float.IsFinite( fromMesh.M11 ) )
				bind[meshToBone[b]] = fromMesh;


		// Bones no rig knows (physics bones such as ponytails and earrings): attach each to the nearest primary-rig bone by bind position so it follows the body instead of staying behind.
		// A heuristic: the files give no hierarchy for them.
		foreach ( var o in orphans )
		{
			if ( parents[o] >= 0 || primaryCount == 0 )
				continue;

			var nearest = -1;
			var nearestDistance = float.MaxValue;
			for ( var j = 0; j < Math.Min( primaryCount, o ); j++ )
			{
				var d = (bind[j].Translation - bind[o].Translation).LengthSquared();
				if ( d < nearestDistance ) { nearestDistance = d; nearest = j; }
			}

			parents[o] = nearest;
		}
		return new SkeletonPlan { Names = names.ToArray(), Parents = parents.ToArray(), ModelBind = bind.ToArray(), MeshBoneToBone = meshToBone, RigPath = rigPath, ExtraBones = added.Count, Deviation = deviation };
	}
}

/// <summary>RED to engine axes for bone transforms. The engine is Z-up, X forward, Y left; RED is Z-up, X right, Y forward: <c>(x, y, z)</c> becomes <c>(y, -x, z)</c>, a rotation of -90 degrees about Z.</summary>
public static class SkeletonAxes
{
	/// <summary>Position (metres) and rotation of a bind-pose matrix in engine axes. A rotation conjugated by a rotation keeps its angle and turns its axis, so the quaternion's vector part goes through the same axis swap as a position.</summary>
	public static void ToEngine( Matrix4x4 model, out Vector3 position, out Quaternion rotation )
	{
		// Remove any scale first; bind scales are 1 within 1.2 % in the rig sweep.
		var x = new Vector3( model.M11, model.M12, model.M13 );
		var y = new Vector3( model.M21, model.M22, model.M23 );
		var z = new Vector3( model.M31, model.M32, model.M33 );
		var pure = new Matrix4x4( model.M11 / x.Length(), model.M12 / x.Length(), model.M13 / x.Length(), 0, model.M21 / y.Length(), model.M22 / y.Length(), model.M23 / y.Length(), 0, model.M31 / z.Length(), model.M32 / z.Length(), model.M33 / z.Length(), 0, 0, 0, 0, 1 );
		var q = Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( pure ) );
		rotation = new Quaternion( q.Y, -q.X, q.Z, q.W );
		position = new Vector3( model.M42, -model.M41, model.M43 );
	}
}
