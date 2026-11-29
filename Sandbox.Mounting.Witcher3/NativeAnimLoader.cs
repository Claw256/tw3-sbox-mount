using Sandbox.Animation;
using Tw3.Archive;
using Tw3.Formats;

namespace Sandbox.Mounting.Witcher3;

/// <summary>
/// Native s&amp;box animation mounting for The Witcher 3:
/// <list type="bullet">
/// <item><description><see cref="RigSkeletonLoader"/>: mounts every <c>.w2rig</c> as <see cref="ResourceType.AnimationSkeleton"/> at <c>mount://witcher3/&lt;rigPathWithoutExt&gt;.skel</c>.</description></item>
/// <item><description><see cref="AnimSetClipsLoader"/> + <see cref="NativeClipLoader"/>: mounts every <c>.w2anims</c> as a parent loader at <c>mount://witcher3/animclips/&lt;setPathWithoutExt&gt;</c> whose <see cref="ResourceLoader.ResolveChild"/> lazily resolves any <c>&lt;clipName&gt;.anim</c> child as <see cref="ResourceType.AnimationClip"/> with no clip-count cap.</description></item>
/// </list>
/// </summary>
static class NativeAnimLoader
{
	internal const float MetresToInches = 39.3700787f;
	const string RigExtension = ".w2rig";
	const string AnimsExtension = ".w2anims";
	internal const string AnimClipsPrefix = "animclips/";

	static readonly Sandbox.Diagnostics.Logger Log = new( "witcher3" );

	/// <summary>Registers all native <c>.skel</c> skeletons and <c>.w2anims</c> parent clip resolvers.</summary>
	public static void Register( MountContext context, Witcher3Mount mount )
	{
		var index = mount.Index;
		var rigs = 0;
		var animSets = 0;

		foreach ( var (path, entry) in index.Files )
		{
			if ( path.EndsWith( RigExtension, StringComparison.OrdinalIgnoreCase ) )
			{
				var stem = path[..^RigExtension.Length];
				context.Add( ResourceType.AnimationSkeleton, stem, new RigSkeletonLoader( entry ) { Flags = ResourceFlags.DeveloperOnly } );
				rigs++;
			}
			else if ( path.EndsWith( AnimsExtension, StringComparison.OrdinalIgnoreCase ) )
			{
				var stem = path[..^AnimsExtension.Length];
				context.Add( ResourceType.Text, $"{AnimClipsPrefix}{stem}", new AnimSetClipsLoader( entry, path ) { Flags = ResourceFlags.DeveloperOnly } );
				animSets++;
			}
		}

		Log.Info( $"Registered native animation resources: {rigs} .w2rig skeletons (.skel), {animSets} .w2anims clip sets (mount://witcher3/{AnimClipsPrefix}.../<clip>.anim)" );
	}

	/// <summary>Clears any static caches on mount shutdown.</summary>
	public static void ClearCaches()
	{
		// Per-set caches live on AnimSetClipsLoader instances and are released in Shutdown().
	}

	/// <summary>Builds the mounted <c>.skel</c> path for a normalized bundle <c>.w2rig</c> path.</summary>
	internal static string SkeletonMountPath( string rigBundlePath )
	{
		var normalized = BundleIndex.NormalizePath( rigBundlePath );
		var stem = normalized.EndsWith( RigExtension, StringComparison.OrdinalIgnoreCase )
			? normalized[..^RigExtension.Length]
			: normalized;
		return $"mount://witcher3/{stem}.skel";
	}

	/// <summary>Converts a RED-space local translation (metres) and orientation quaternion to an s&amp;box engine-space <see cref="Transform"/> (inches, Z-up, X-forward, Y-left, uniform scale 1).</summary>
	internal static Transform ToEngineTransform( System.Numerics.Vector3 translation, System.Numerics.Quaternion rotation )
	{
		var pos = ToEnginePosition( translation );
		var rot = new Rotation( rotation.Y, -rotation.X, rotation.Z, rotation.W );
		var lenSq = rot.x * rot.x + rot.y * rot.y + rot.z * rot.z + rot.w * rot.w;
		if ( !rot.IsFinite || !float.IsFinite( lenSq ) || lenSq <= 1e-12f )
			rot = Rotation.Identity;
		else
			rot = rot.Normal;

		return new Transform( pos, rot, 1f );
	}

	/// <summary>Converts a RED-space position/offset (metres) to s&amp;box engine space (inches).</summary>
	internal static Vector3 ToEnginePosition( System.Numerics.Vector3 v )
	{
		var pos = new Vector3( v.Y, -v.X, v.Z ) * MetresToInches;
		return pos.IsFinite ? pos : Vector3.Zero;
	}

	/// <summary>Console command that tests loading Geralt's native skeleton and a native animation clip via <see cref="ResourceLoader.ResolveChild"/>.</summary>
	[ConCmd( "witcher3_anim_test", Help = "Test loading Geralt's native .skel skeleton and a native .anim clip via ResolveChild. Usage: witcher3_anim_test [setPathWithoutExt] [clipName]" )]
	public static void AnimTestCommand( string? setPath = null, string? clipName = null )
	{
		const string defaultSkeletonPath = "mount://witcher3/characters/base_entities/man_base/man_base.skel";
		var targetSet = string.IsNullOrWhiteSpace( setPath )
			? "animations/man/movement/man_geralt_movement"
			: BundleIndex.NormalizePath( setPath );
		if ( targetSet.EndsWith( AnimsExtension, StringComparison.OrdinalIgnoreCase ) )
			targetSet = targetSet[..^AnimsExtension.Length];

		var targetClip = string.IsNullOrWhiteSpace( clipName )
			? "locomotion_walk_cycle_fast_forward"
			: clipName.Trim();
		if ( targetClip.EndsWith( ".anim", StringComparison.OrdinalIgnoreCase ) )
			targetClip = targetClip[..^5];

		var clipPath = $"mount://witcher3/{AnimClipsPrefix}{targetSet}/{targetClip}.anim";

		Log.Info( $"[witcher3_anim_test] Loading skeleton: {defaultSkeletonPath}" );
		var skeleton = Skeleton.Load( defaultSkeletonPath );
		if ( !skeleton.IsValid() )
		{
			Log.Warning( $"[witcher3_anim_test] FAILED to load skeleton: {defaultSkeletonPath}" );
		}
		else
		{
			Log.Info( $"[witcher3_anim_test] Skeleton OK: {skeleton.ResourcePath} | bones={skeleton.BoneCount}" );
		}

		Log.Info( $"[witcher3_anim_test] Loading clip via ResolveChild: {clipPath}" );
		var clip = Clip.Load( clipPath );
		if ( !clip.IsValid() )
		{
			Log.Warning( $"[witcher3_anim_test] FAILED to load clip: {clipPath}" );
			return;
		}

		var rootEnd = clip.GetRootMotion( 1f );
		Log.Info(
			$"[witcher3_anim_test] Clip OK: {clip.ResourcePath} | frames={clip.FrameCount}, duration={clip.Duration:F3}s, fps={clip.FrameRate:F2}, " +
			$"tracks={clip.TrackCount}, bound={clip.IsBound}, skeleton={clip.SkeletonName}, rootMotionEnd={rootEnd.Position}" );
	}
}

/// <summary>Loads one <c>.w2rig</c> bundle entry as a native s&amp;box <see cref="Skeleton"/> (<c>.skel</c>).</summary>
sealed class RigSkeletonLoader( BundleEntry file ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "skel", Path );
		var rig = W2Rig.Parse( file.Bundle.Read( file ) );
		if ( rig.BoneNames.Count == 0 )
			throw new InvalidDataException( $"{file.Name}: rig has no bones" );

		var order = rig.ParentFirstOrder();
		var builder = new SkeletonBuilder();
		var seenNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var resolvedNames = new string[rig.BoneNames.Count];

		foreach ( var i in order )
		{
			var raw = string.IsNullOrWhiteSpace( rig.BoneNames[i] ) ? $"bone_{i}" : rig.BoneNames[i].Trim();
			var name = raw;
			if ( !seenNames.Add( name ) )
			{
				var suffix = 1;
				do { name = $"{raw}_{i}_{suffix++}"; }
				while ( !seenNames.Add( name ) );
			}

			resolvedNames[i] = name;

			var parentIdx = rig.Parents[i];
			var parentName = parentIdx >= 0 && parentIdx < resolvedNames.Length && parentIdx != i
				? resolvedNames[parentIdx]
				: null;

			var local = rig.LocalBind[i];
			builder.AddBone( name, NativeAnimLoader.ToEngineTransform( local.Translation, local.Rotation ), parentName );
		}

		return builder.Create( Path );
	}
}

/// <summary>
/// Parent loader for one <c>.w2anims</c> set registered at <c>mount://witcher3/animclips/&lt;setPathWithoutExt&gt;</c>.
/// Lazily parses the CR2W animation headers on first child lookup and resolves any <c>&lt;clipName&gt;.anim</c> via <see cref="ResolveChild"/>.
/// </summary>
sealed class AnimSetClipsLoader( BundleEntry file, string normalizedPath ) : ResourceLoader<Witcher3Mount>
{
	const string ClipExtension = ".anim";

	readonly object _lock = new();
	W2Anims? _set;
	Dictionary<string, W2Animation>? _byName;
	readonly Dictionary<int, (string RigPath, W2Rig Rig)> _rigByBoneCount = new();

	internal string NormalizedPath => normalizedPath;

	(W2Anims Set, Dictionary<string, W2Animation> ByName) EnsureParsed()
	{
		lock ( _lock )
		{
			if ( _set is not null && _byName is not null )
				return (_set, _byName);

			var parsed = W2Anims.Parse( file.Bundle.Read( file ) );
			var byName = new Dictionary<string, W2Animation>( parsed.Animations.Count, StringComparer.OrdinalIgnoreCase );
			foreach ( var anim in parsed.Animations )
			{
				if ( !string.IsNullOrWhiteSpace( anim.Name ) )
					byName.TryAdd( anim.Name, anim );
			}

			_set = parsed;
			_byName = byName;
			return (parsed, byName);
		}
	}

	internal (string RigPath, W2Rig Rig) ResolveRig( Witcher3Mount host, DecodedAnimation data )
	{
		lock ( _lock )
		{
			if ( _rigByBoneCount.TryGetValue( data.BoneCount, out var cached ) )
				return cached;
		}

		var frame0 = new BoneFrame[data.BoneCount];
		for ( var b = 0; b < data.BoneCount; b++ )
			frame0[b] = data.Sample( b, 0f );

		var pick = host.Rigs.PickForAnimation( frame0 );
		if ( pick.Rig is null || pick.Path is null )
			throw new NotSupportedException( $"{normalizedPath}: no rig with {data.BoneCount} bones" );

		var result = (pick.Path, pick.Rig);
		lock ( _lock )
		{
			_rigByBoneCount[data.BoneCount] = result;
		}

		return result;
	}

	protected override ResourceLoader? ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.AnimationClip;

		// Only direct children: <clipName>.anim
		if ( string.IsNullOrEmpty( name ) || name.Contains( '/' ) || !name.EndsWith( ClipExtension, StringComparison.OrdinalIgnoreCase ) )
			return null;

		var clipName = name[..^ClipExtension.Length];
		if ( string.IsNullOrWhiteSpace( clipName ) )
			return null;

		try
		{
			var (_, byName) = EnsureParsed();
			if ( !byName.TryGetValue( clipName, out var anim ) )
				return null;

			return new NativeClipLoader( this, anim );
		}
		catch ( Exception ex )
		{
			Log.Warning( $"witcher3: failed to resolve clip '{name}' in '{normalizedPath}': {ex.Message}" );
			return null;
		}
	}

	protected override object Load()
	{
		Witcher3Mount.Trace( "animset_list", Path );
		var (set, _) = EnsureParsed();
		return string.Join( "\n", set.Animations.Select( a => a.Name ) );
	}

	protected override void Shutdown()
	{
		lock ( _lock )
		{
			_set = null;
			_byName = null;
			_rigByBoneCount.Clear();
		}
	}
}

/// <summary>Loads one <see cref="W2Animation"/> from a parent <see cref="AnimSetClipsLoader"/> into a native s&amp;box <see cref="Clip"/> (<c>.anim</c>).</summary>
sealed class NativeClipLoader( AnimSetClipsLoader setLoader, W2Animation animation ) : ResourceLoader<Witcher3Mount>
{
	protected override object Load()
	{
		Witcher3Mount.Trace( "animclip", Path );
		var setPath = setLoader.NormalizedPath;
		byte[] ReadBuffer( int n ) => Host.Index.Read( $"{setPath}.{n}.buffer" );

		var data = animation.Decode( ReadBuffer );
		if ( data.BoneCount <= 0 || data.NumFrames < 1 )
			throw new NotSupportedException( $"{setPath}/{animation.Name}: empty animation ({data.BoneCount} bones, {data.NumFrames} frames)" );

		var (rigPath, rig) = setLoader.ResolveRig( Host, data );
		var skelPath = NativeAnimLoader.SkeletonMountPath( rigPath );
		var skeleton = Skeleton.Load( skelPath );
		if ( !skeleton.IsValid() )
			throw new InvalidOperationException( $"{setPath}/{animation.Name}: failed to load native skeleton '{skelPath}'" );

		var order = rig.ParentFirstOrder();
		if ( skeleton.BoneCount != order.Length )
			throw new InvalidOperationException( $"{setPath}/{animation.Name}: skeleton '{skelPath}' has {skeleton.BoneCount} bones, expected {order.Length}" );

		var dt = data.Dt > 0f ? data.Dt : ( animation.FramesPerSecond > 0f ? 1f / animation.FramesPerSecond : 1f / 30f );
		var fps = 1f / dt;
		if ( !float.IsFinite( fps ) || fps <= 0f )
			fps = 30f;

		var trajectory = FindBoneIndex( rig, ClipData.TrajectoryBone );
		var hasTrajectory = trajectory >= 0 && data.Positions[trajectory].Values.Length > 1;

		var frames = data.Resample();
		var trajectoryOrigin = hasTrajectory ? frames[trajectory][0].Translation : System.Numerics.Vector3.Zero;

		var builder = new ClipBuilder
		{
			Skeleton = skeleton,
			FrameRate = fps,
		};

		var transforms = new Transform[order.Length];
		for ( var f = 0; f < data.NumFrames; f++ )
		{
			for ( var o = 0; o < order.Length; o++ )
			{
				var b = order[o];
				var bone = frames[b][f];
				var local = rig.LocalBind[b];

				// Match AnimLoader / ClipData semantics: root stays at bind pose; missing tracks fall back to bind pose;
				// Trajectory drift is subtracted from root-level bones and exposed as clip root motion instead.
				var animated = rig.Parents[b] >= 0;
				var translation = animated && data.Positions[b].Values.Length > 0 ? bone.Translation : local.Translation;
				var rotation = animated && data.Orientations[b].Values.Length > 0 ? bone.Rotation : local.Rotation;
				if ( hasTrajectory && animated && b != trajectory && rig.Parents[b] >= 0 && rig.Parents[rig.Parents[b]] < 0 )
					translation -= frames[trajectory][f].Translation;

				transforms[o] = NativeAnimLoader.ToEngineTransform( translation, rotation );
			}

			var motion = hasTrajectory
				? new Transform( NativeAnimLoader.ToEnginePosition( frames[trajectory][f].Translation - trajectoryOrigin ), Rotation.Identity, 1f )
				: Transform.Zero;

			builder.AddFrame( transforms, motion );
		}

		return builder.Create( Path );
	}

	static int FindBoneIndex( W2Rig rig, string boneName )
	{
		for ( var i = 0; i < rig.BoneNames.Count; i++ )
		{
			if ( string.Equals( rig.BoneNames[i], boneName, StringComparison.Ordinal ) )
				return i;
		}

		return -1;
	}
}
