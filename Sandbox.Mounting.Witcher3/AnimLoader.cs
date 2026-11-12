using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Builds a <c>.w2anims</c> set into a model that has a skeleton and animations but no geometry. The set names no rig, so the rig with the same bone count whose bind pose
/// agrees best with the first animation is used. Skinned mesh parts (their own pruned skeletons, same bone names) draw on it through <c>SkinnedModelRenderer.BoneMergeTarget</c>.
/// Only the first <see cref="MaxAnimations"/> animations are built: each is frames x bones transforms, and big sets hold hundreds.
/// </summary>
class AnimLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{

	public const int MaxAnimations = 24;
	const float MetresToInches = 39.3700787f;

	protected override object Load()
	{
		Witcher3Mount.Trace( "anims", Path );
		var set = W2Anims.Parse( file.Bundle.Read( file ) );
		var path = BundleIndex.NormalizePath( file.Name );
		byte[] Buffer( int n ) => Host.Index.Read( $"{path}.{n}.buffer" );

		var candidates = set.Animations.Where( a => a.BoneCount > 0 && a.FrameCount > 0 ).Take( MaxAnimations ).ToList();
		if ( candidates.Count == 0 )
			throw new NotSupportedException( $"{file.Name}: no animation with data" );

		var decoded = new List<(W2Animation Animation, DecodedAnimation Data)>();
		foreach ( var animation in candidates )
		{
			try { decoded.Add( (animation, animation.Decode( Buffer )) ); }
			catch ( InvalidDataException ) { }
			catch ( ArgumentException ) { }
		}

		if ( decoded.Count == 0 )
			throw new NotSupportedException( $"{file.Name}: no animation could be decoded" );

		var first = decoded[0].Data;
		var frame0 = Enumerable.Range( 0, first.BoneCount ).Select( b => first.Sample( b, 0 ) ).ToArray();
		var pick = Host.Rigs.PickForAnimation( frame0 );
		var rig = pick.Rig ?? throw new NotSupportedException( $"{file.Name}: no rig with {first.BoneCount} bones" );

		Log.Info( $"witcher3: {path}: rig {pick.Path} (score {pick.Score:F2}, {pick.Candidates} candidates), {rig.BoneNames.Count} bones, {decoded.Count} animations" );

		var builder = Model.Builder.WithName( Path );
		var bind = rig.ModelBind();
		// The engine skeleton lists parents first; animation frames follow that order, so the rig's own order is permuted.
		var order = rig.ParentFirstOrder();
		foreach ( var i in order )
		{
			SkeletonAxes.ToEngine( bind[i], out var position, out var rotation );
			builder.AddBone( rig.BoneNames[i], new Vector3( position.X, position.Y, position.Z ) * MetresToInches, new Rotation( rotation.X, rotation.Y, rotation.Z, rotation.W ), rig.Parents[i] < 0 ? null : rig.BoneNames[rig.Parents[i]] );
		}

		// A model without any mesh may not get a scene object that evaluates animation, so it carries one degenerate triangle.
		// The material is named like MeshLoader's (model path without .vmdl, then _dummy.vmat), so its resource name has a valid extension.
		var dummy = new Mesh( Material.Create( $"{(Path.EndsWith( ".vmdl" ) ? Path[..^5] : Path)}_dummy.vmat", "shaders/complex.shader" ) );
		var triangle = new[] { new Vertex( Vector3.Zero, Vector3.Up, Vector3.Forward, Vector4.Zero ), new Vertex( Vector3.Zero, Vector3.Up, Vector3.Forward, Vector4.Zero ), new Vertex( Vector3.Zero, Vector3.Up, Vector3.Forward, Vector4.Zero ) };
		dummy.CreateVertexBuffer( 3, triangle.AsSpan() );
		dummy.CreateIndexBuffer( 3, new[] { 0, 1, 2 }.AsSpan() );
		var box = new BBox( new Vector3( -64, -64, 0 ), new Vector3( 64, 64, 128 ) );
		dummy.Bounds = box;
		builder.AddMesh( dummy );
		builder.WithViewBounds( box ).WithHullBounds( box );

		// Locomotion carries its forward motion in the "Trajectory" bone (a sibling under the root) and also bakes it into the root-level bones (pelvis, IK targets).
		// Measured on man_heavy_movement: the pelvis drifts by the Trajectory track's translation. Subtracting it keeps the walk in place.
		var trajectory = rig.BoneNames.ToList().IndexOf( "Trajectory" );

		foreach ( var (animation, data) in decoded )
		{
			if ( data.BoneCount != rig.BoneNames.Count || data.NumFrames < 1 )
				continue;

			var dt = data.Dt > 0 ? data.Dt : 1f / Math.Max( 1f, animation.FramesPerSecond );
			Log.Info( $"witcher3: animation {animation.Name}: {data.NumFrames} frames, dt {dt}, duration {data.Duration}, fps {animation.FramesPerSecond}, {data.BoneCount} bones" );
			var builderAnimation = builder.AddAnimation( animation.Name, 1f / dt ).WithLooping();
			var frames = data.Resample();
			var transforms = new Transform[rig.BoneNames.Count];
			for ( var f = 0; f < data.NumFrames; f++ )
			{
				for ( var o = 0; o < transforms.Length; o++ )
				{
					var b = order[o];
					// A bone without keys for a track keeps the rig's bind value (assumed; the file does not say).
					var bone = frames[b][f];
					var local = rig.LocalBind[b];
					// The root bone's own track carries a 180 degree turn about (0, 1, 1) that lays the whole body down (measured with anim-pose), so the root stays at its bind pose.
					var animated = rig.Parents[b] >= 0;
					var translation = animated && data.Positions[b].Values.Length > 0 ? bone.Translation : local.Translation;
					var rotation = animated && data.Orientations[b].Values.Length > 0 ? bone.Rotation : local.Rotation;
					if ( animated && trajectory >= 0 && b != trajectory && rig.Parents[b] >= 0 && rig.Parents[rig.Parents[b]] < 0 && data.Positions[trajectory].Values.Length > 1 )
						translation -= frames[trajectory][f].Translation;

					// A local transform is conjugated by the same axis change as a model-space one: position (x, y, z) -> (y, -x, z), rotation axis likewise.
					transforms[o] = new Transform( new Vector3( translation.Y, -translation.X, translation.Z ) * MetresToInches, new Rotation( rotation.Y, -rotation.X, rotation.Z, rotation.W ) );
				}

				builderAnimation.AddFrame( transforms );
			}
		}

		return builder.Create();
	}
}
