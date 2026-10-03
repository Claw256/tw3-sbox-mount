using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

/// <summary>Vertex with blend indices and weights (u8 x4 each), to test skinning with a hand-made model.</summary>
[StructLayout( LayoutKind.Sequential, Pack = 1 )]
public struct Tw3SkinVertex
{
	[VertexLayout.Position] public Vector3 Position;
	[VertexLayout.Normal] public Vector3 Normal;
	[VertexLayout.Tangent] public Vector4 Tangent;
	[VertexLayout.TexCoord] public Vector2 TexCoord;
	[VertexLayout.BlendIndices] public Color32 BlendIndices;
	[VertexLayout.BlendWeight] public Color32 BlendWeights;
}

/// <summary>Skeleton and animation API probes (phase 5, task 1).</summary>
public static class Tw3SkelProbe
{
	/// <summary>
	/// tw3_skeltest [boneMode world|local] [frameMode local|world] [shader] [x y z] - three bones up the z axis, a 3-level strip skinned one bone per level,
	/// a two-frame animation that pitches bone 1; spawns a SkinnedModelRenderer (play mode). Frame 0 is the bind pose, frame 1 the bend.
	/// </summary>
	[ConCmd( "tw3_skeltest" )]
	public static void SkelTest( string boneMode = "world", string frameMode = "local", string shader = "default", float x = 0, float y = 0, float z = 0, float rot0 = 0 )
	{
		var scene = Game.ActiveScene;
		if ( scene is null ) { Log.Warning( "tw3_skeltest: no active scene" ); return; }

		// bones: b0 at z=0, b1 at z=32, b2 at z=64 (world); local = parent-relative
		var world = new[] { new Vector3( 0, 0, 0 ), new Vector3( 0, 0, 32 ), new Vector3( 0, 0, 64 ) };
		var builder = Model.Builder.WithName( "tw3_skeltest" );
		for ( var i = 0; i < 3; i++ )
		{
			var p = boneMode == "world" ? world[i] : (i == 0 ? world[0] : world[i] - world[i - 1]);
			builder.AddBone( $"b{i}", p, i == 0 ? Rotation.FromPitch( rot0 ) : Rotation.FromPitch( rot0 ), i == 0 ? null : $"b{i - 1}" );
		}

		// strip: 4 levels (z = 0, 32, 64, 96), two columns (y = -8, 8), weights: 0 -> b0, 32 -> b1, 64 -> b2, 96 -> b2
		var boneOfLevel = new[] { 0, 1, 2, 2 };
		var verts = new List<Tw3SkinVertex>();
		for ( var l = 0; l < 4; l++ )
			foreach ( var yy in new[] { -8f, 8f } )
				verts.Add( new Tw3SkinVertex
				{
					Position = new Vector3( 0, yy, l * 32 ),
					Normal = new Vector3( 1, 0, 0 ),
					Tangent = new Vector4( 0, 1, 0, 1 ),
					TexCoord = new Vector2( yy > 0 ? 1 : 0, l / 3f ),
					BlendIndices = new Color32( (byte)boneOfLevel[l], 0, 0, 0 ),
					BlendWeights = new Color32( 255, 0, 0, 0 )
				} );

		var indices = new List<int>();
		for ( var l = 0; l < 3; l++ )
		{
			var a = l * 2; var b = a + 1; var c = a + 2; var d = a + 3;
			// front faces +x; two-sided look comes from also adding the reverse
			indices.AddRange( new[] { a, c, b, b, c, d } );
			indices.AddRange( new[] { a, b, c, b, d, c } );
		}

		Material material = Material.Create( "tw3_skeltest", shader == "default" ? "shaders/complex.shader" : shader );
		if ( shader == "default" ) material.Set( "Color", Texture.White );
		else { material.Set( "g_tColor", Texture.White ); material.Set( "g_tNormal", Texture.White ); }
		var mesh = new Mesh( material );
		mesh.CreateVertexBuffer( verts.Count, verts.ToArray().AsSpan() );
		mesh.CreateIndexBuffer( indices.Count, indices.ToArray().AsSpan() );
		var bounds = new BBox( new Vector3( -64, -64, -8 ), new Vector3( 64, 64, 120 ) );
		mesh.Bounds = bounds;
		builder.AddMesh( mesh );
		builder.WithViewBounds( bounds ).WithHullBounds( bounds );

		// animation: frame 0 bind, frame 1 pitches bone 1 by 60 degrees
		var anim = builder.AddAnimation( "bend", 2 ).WithLooping();
		var f0 = new Transform[3];
		var f1 = new Transform[3];
		for ( var i = 0; i < 3; i++ )
		{
			var p = frameMode == "world" ? world[i] : (i == 0 ? world[0] : world[i] - world[i - 1]);
			f0[i] = new Transform( p, Rotation.Identity );
			f1[i] = new Transform( p, i == 1 ? Rotation.FromPitch( 60 ) : Rotation.Identity );
		}
		anim.AddFrame( f0 );
		anim.AddFrame( f1 );

		var model = builder.Create();
		Log.Info( $"tw3_skeltest: model valid={model.IsValid()} bones={model.BoneCount} anims={model.AnimationCount}" );

		var go = scene.CreateObject();
		go.Name = "tw3_skeltest";
		go.WorldPosition = new Vector3( x, y, z );
		var r = go.Components.Create<SkinnedModelRenderer>();
		r.Model = model;
		Log.Info( $"tw3_skeltest: spawned boneMode={boneMode} frameMode={frameMode} shader={shader}" );
	}

	/// <summary>tw3_skinmodel path.w2mesh [x y z yaw] - spawns a mounted (skinned) mesh with a SkinnedModelRenderer in bind pose and logs its skeleton.</summary>
	[ConCmd( "tw3_skinmodel" )]
	public static void SkinModel( string path, float x = 0, float y = 0, float z = 0, float yaw = 0, bool merge = false )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vmdl" ) ) full += ".vmdl";

		var model = Model.Load( full );
		if ( model is null || !model.IsValid() || model.IsError ) { Log.Warning( $"tw3_skinmodel: couldn't load {full}" ); return; }

		var go = Game.ActiveScene.CreateObject();
		go.Name = "tw3_model";
		go.WorldPosition = new Vector3( x, y, z );
		go.WorldRotation = Rotation.FromYaw( yaw );
		var r = go.Components.Create<SkinnedModelRenderer>();
		r.Model = model;
		r.UseAnimGraph = false;
		if ( merge && animRoot is not null && animRoot.IsValid() )
		{
			go.Parent = animRoot.GameObject;
			go.LocalPosition = Vector3.Zero;
			go.LocalRotation = Rotation.Identity;
			r.BoneMergeTarget = animRoot;
		}

		Log.Info( $"tw3_skinmodel:{path} bones={model.BoneCount} bounds {model.Bounds.Mins}..{model.Bounds.Maxs} materials={model.Materials.Count()}" );
		var tw = r.GetBoneTransforms( true );
		for ( var i = 0; i < Math.Min( tw.Length, 12 ); i++ )
			Log.Info( $"  bone {i} {model.GetBoneName( i )} parent={model.GetBoneParent( i )} bind={model.GetBoneTransform( i ).Position} world={tw[i].Position}" );
	}

	static SkinnedModelRenderer? animRoot;

	/// <summary>tw3_animplay path.w2anims [animation] [x y z yaw] - spawns the set's skeleton model ("tw3_anim_root") and plays one animation, looping; skinned parts spawned with tw3_skinmodel ... merge=true follow it.</summary>
	[ConCmd( "tw3_animplay" )]
	public static void AnimPlay( string path, string animation = "", float x = 0, float y = 0, float z = 0, float yaw = 0 )
	{
		var full = $"mount://witcher3/{path.Trim( '/' )}";
		if ( !full.EndsWith( ".vmdl" ) ) full += ".vmdl";

		var model = Model.Load( full );
		if ( model is null || !model.IsValid() || model.IsError ) { Log.Warning( $"tw3_animplay: couldn't load {full}" ); return; }

		Log.Info( $"tw3_animplay: bones={model.BoneCount} animations={model.AnimationCount} [{string.Join( ", ", model.AnimationNames.Take( 12 ) )}]" );

		var go = Game.ActiveScene.CreateObject();
		go.Name = "tw3_anim_root";
		go.WorldPosition = new Vector3( x, y, z );
		go.WorldRotation = Rotation.FromYaw( yaw );
		var r = go.Components.Create<SkinnedModelRenderer>();
		r.Model = model;
		r.UseAnimGraph = false;
		r.Sequence.Name = animation == "" ? model.AnimationNames.First() : animation;
		r.Sequence.Looping = true;
		animRoot = r;
		Log.Info( $"tw3_animplay: playing {r.Sequence.Name} dur={r.Sequence.Duration}" );
		for ( var i = 0; i < model.BoneCount; i++ )
			Log.Info( $"  skel {i} {model.GetBoneName( i )} parent={model.GetBoneParent( i )} bind={model.GetBoneTransform( i ).Position}" );
	}

	/// <summary>tw3_animtime t - pauses tw3_anim_root and sets its time (seconds), to compare poses.</summary>
	[ConCmd( "tw3_animtime" )]
	public static void AnimTime( float t )
	{
		if ( animRoot is null || !animRoot.IsValid() ) return;
		animRoot.PlaybackRate = 0;
		animRoot.Sequence.Time = t;
		Log.Info( $"tw3_animtime: {animRoot.Sequence.Name} t={t} readTime={animRoot.Sequence.Time} dur={animRoot.Sequence.Duration}" );
		var tw = animRoot.GetBoneTransforms( true );
		var model = animRoot.Model;
		for ( var i = 0; i < model.BoneCount; i++ )
		{
			var n = model.GetBoneName( i );
			if ( n is "pelvis" or "torso3" or "head" or "l_thigh" or "r_thigh" or "l_hand" or "r_hand" or "l_foot" or "r_foot" )
				Log.Info( $"  {n}: pos={tw[i].Position} bind={model.GetBoneTransform( i ).Position}" );
		}
	}

	/// <summary>tw3_bonebend boneName pitchDegrees - rotates one bone of every tw3_model skinned object about its own position (world space), to see which vertices follow it.</summary>
	[ConCmd( "tw3_bonebend" )]
	public static void BoneBend( string bone, float pitch = 30, string mode = "world" )
	{
		foreach ( var go in Game.ActiveScene.GetAllObjects( true ).Where( o => o.Name == "tw3_model" ) )
		{
			var r = go.Components.Get<SkinnedModelRenderer>();
			if ( r is null ) continue;
			var b = r.Model.Bones.GetBone( bone );
			if ( b is null ) { Log.Warning( $"tw3_bonebend: no bone {bone}" ); continue; }
			if ( !r.TryGetBoneTransform( bone, out var tx ) ) { Log.Warning( "tw3_bonebend: no transform" ); continue; }
			tx.Rotation = Rotation.FromAxis( go.WorldRotation.Right, pitch ) * tx.Rotation;
			Log.Info( $"tw3_bonebend: {bone} world before={tx.Position} (object at {go.WorldPosition})" );
			r.SetBoneTransform( b, mode == "local" ? go.WorldTransform.ToLocal( tx ) : tx );
			Log.Info( $"tw3_bonebend: {bone} pitched {pitch} mode={mode}" );
		}
	}

	/// <summary>tw3_skelpose [seqname] [time] - plays/pauses the tw3_skeltest animation at a given time (sets Sequence name and time).</summary>
	[ConCmd( "tw3_skelpose" )]
	public static void SkelPose( string sequence = "bend", float time = 0 )
	{
		foreach ( var go in Game.ActiveScene.GetAllObjects( true ).Where( o => o.Name == "tw3_skeltest" ) )
		{
			var r = go.Components.Get<SkinnedModelRenderer>();
			if ( r is null ) continue;
			r.UseAnimGraph = false;
			r.Sequence.Name = sequence;
			r.Sequence.Looping = false;
			r.PlaybackRate = 0;
			r.Sequence.Time = time;
			Log.Info( $"tw3_skelpose: {sequence} t={time} readback name={r.Sequence.Name} time={r.Sequence.Time} dur={r.Sequence.Duration} seqs=[{string.Join( ",", r.Model.AnimationNames )}]" );
			var tw = r.GetBoneTransforms( true );
			for ( var i = 0; i < tw.Length; i++ )
				Log.Info( $"  bone {i} world-space animated={tw[i].Position} rot={tw[i].Rotation.Angles()}" );
			var tx = r.GetBoneTransforms( false );
			for ( var i = 0; i < r.Model.BoneCount; i++ )
				Log.Info( $"  bone {i} {r.Model.GetBoneName( i )} bind={r.Model.GetBoneTransform( i ).Position} animated(model space)={tx[i].Position} rot={tx[i].Rotation.Angles()}" );
		}
	}
}
