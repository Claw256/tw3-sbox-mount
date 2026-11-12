using System.Text;

namespace Tw3.Formats;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>
/// Clip data (<c>.clips</c>): every usable animation of a <c>.w2anims</c> set, sampled to dense frames, on the rig that the set is played with, in engine space.
/// The game project samples these clips itself (its own animator sets bones with <c>SetBoneTransform</c>, docs\CLIPDATA.md). Layout: docs\CLIPDATA.md.
/// Values are the ones <c>AnimLoader</c> puts into its animation frames: the same decoders (<see cref="W2Animation.Decode"/>, <see cref="DecodedAnimation.Resample"/>),
/// the same Trajectory subtraction and the same axis conversion (see <see cref="Build"/>).
/// </summary>
public static class ClipData
{
	/// <summary>The bytes 'T' 'W' '3' 'C' in file order (a little-endian u32).</summary>
	public const uint Magic = 0x43335754;
	public const ushort Version = 1;

	/// <summary>Clip flag: scale values follow the pose (only when a bone of the clip has a scale other than one).</summary>
	public const uint FlagScale = 1;
	/// <summary>Clip flag: a root delta track follows (the rig has a Trajectory bone with more than one position key).</summary>
	public const uint FlagRoot = 2;
	/// <summary>Clip flag: the clip loops (always set, as <c>AnimLoader</c> does with <c>WithLooping()</c>).</summary>
	public const uint FlagLoop = 4;

	/// <summary>The rig bone the locomotion carries its forward motion in (AnimLoader.cs, the Trajectory subtraction).</summary>
	public const string TrajectoryBone = "Trajectory";

	const float MetresToInches = 39.3700787f;

	/// <summary>A local transform in engine space (AnimLoader.cs line 96): (x, y, z) -> (y, -x, z) times 39.37.</summary>
	public static Vector3 ToEnginePosition( Vector3 t ) => new Vector3( t.Y, -t.X, t.Z ) * MetresToInches;

	/// <summary>A rotation in engine space: the same axis change as a position (x, y, z, w) -> (y, -x, z, w).</summary>
	public static Quaternion ToEngineRotation( Quaternion q ) => new Quaternion( q.Y, -q.X, q.Z, q.W );

	/// <summary>
	/// Builds the clip file of a set. <paramref name="readBuffer"/> reads a deferred buffer (as <c>AnimLoader</c> does), <paramref name="pickRig"/> chooses the rig from the first
	/// decoded animation's frame-0 poses (as <c>AnimLoader</c> does with <c>Host.Rigs.PickForAnimation</c>). Animations that do not decode, have no positive frame step,
	/// or whose bone count differs from the rig are skipped and reported through <paramref name="log"/>.
	/// </summary>
	public static byte[] Build( W2Anims set, Func<int, byte[]> readBuffer, Func<BoneFrame[], W2Rig?> pickRig, Action<string>? log = null )
	{
		var decoded = new List<(W2Animation Animation, DecodedAnimation Data)>();
		foreach ( var animation in set.Animations )
		{
			if ( animation.BoneCount <= 0 || animation.FrameCount <= 0 )
				continue;

			try { decoded.Add( (animation, animation.Decode( readBuffer )) ); }
			catch ( InvalidDataException e ) { log?.Invoke( $"skipped {animation.Name}: {e.Message}" ); }
			catch ( ArgumentException e ) { log?.Invoke( $"skipped {animation.Name}: {e.Message}" ); }
		}

		if ( decoded.Count == 0 )
			throw new NotSupportedException( "no animation could be decoded" );

		// The rig comes from the first decoded animation's frame-0 poses, as before. A set can mix bone counts (dwarf_movement: 49 animations with 84 bones, 10 with 94, and
		// no rig has 84), so when no rig fits that count the other counts are tried, most common first; the first count with a rig decides the clip set.
		var counts = new List<int> { decoded[0].Data.BoneCount };
		counts.AddRange( decoded.GroupBy( d => d.Data.BoneCount ).OrderByDescending( g => g.Count() ).Select( g => g.Key ).Where( c => c != counts[0] ) );
		W2Rig? rig = null;
		foreach ( var count in counts )
		{
			var sample = decoded.First( d => d.Data.BoneCount == count ).Data;
			var frame0 = Enumerable.Range( 0, count ).Select( b => sample.Sample( b, 0 ) ).ToArray();
			rig = pickRig( frame0 );
			if ( rig is not null )
				break;
		}

		if ( rig is null )
			throw new NotSupportedException( $"no rig with {string.Join( " or ", counts )} bones" );

		// AnimLoader's engine bone order: parents first. order[o] is the rig bone of engine bone o.
		var order = rig.ParentFirstOrder();
		var engineOf = new int[order.Length];
		for ( var o = 0; o < order.Length; o++ )
			engineOf[order[o]] = o;

		var trajectory = rig.BoneNames.ToList().IndexOf( TrajectoryBone );
		var kept = new List<(W2Animation Animation, DecodedAnimation Data)>();
		foreach ( var (animation, data) in decoded )
		{
			if ( data.BoneCount != rig.BoneNames.Count || data.NumFrames < 1 )
			{
				log?.Invoke( $"skipped {animation.Name}: {data.BoneCount} bones, rig has {rig.BoneNames.Count}" );
				continue;
			}

			// AnimLoader would resample every frame at time 0 here (Resample uses Dt, not 1/fps), so such an animation is left out.
			if ( !(data.Dt > 0) )
			{
				log?.Invoke( $"skipped {animation.Name}: frame step {data.Dt}" );
				continue;
			}

			kept.Add( (animation, data) );
		}

		if ( kept.Count == 0 )
			throw new NotSupportedException( $"no animation matches the rig's {rig.BoneNames.Count} bones" );

		using var ms = new MemoryStream();
		using ( var w = new BinaryWriter( ms, Encoding.UTF8, leaveOpen: true ) )
		{
			w.Write( Magic );
			w.Write( Version );
			w.Write( (ushort)0 );
			w.Write( (uint)order.Length );
			w.Write( (uint)kept.Count );

			for ( var o = 0; o < order.Length; o++ )
			{
				var b = order[o];
				w.Write( rig.Parents[b] < 0 ? -1 : engineOf[rig.Parents[b]] );
				WriteName( w, rig.BoneNames[b] );
			}

			// Bind pose: the rig's local transforms, converted like AnimLoader's animated ones (its scale is not used there, so it is not stored).
			for ( var o = 0; o < order.Length; o++ )
			{
				var local = rig.LocalBind[order[o]];
				WriteVector( w, ToEnginePosition( local.Translation ) );
				WriteQuaternion( w, ToEngineRotation( local.Rotation ) );
			}

			foreach ( var (animation, data) in kept )
				WriteClip( w, rig, order, animation.Name, data, trajectory );
		}

		return ms.ToArray();
	}

	static void WriteClip( BinaryWriter w, W2Rig rig, int[] order, string name, DecodedAnimation data, int trajectory )
	{
		var frames = data.Resample();
		var count = data.NumFrames;
		var hasScale = frames.Any( bone => bone.Any( f => (f.Scale - Vector3.One).Length() > 1e-6f ) );
		var hasRoot = trajectory >= 0 && data.Positions[trajectory].Values.Length > 1;
		var flags = FlagLoop | (hasScale ? FlagScale : 0) | (hasRoot ? FlagRoot : 0);

		WriteName( w, name );
		w.Write( data.Duration );
		w.Write( data.Dt );
		w.Write( 1f / data.Dt );
		w.Write( (uint)count );
		w.Write( flags );

		for ( var f = 0; f < count; f++ )
		{
			for ( var o = 0; o < order.Length; o++ )
			{
				var b = order[o];
				Local( rig, data, frames, trajectory, b, f, out var position, out var rotation );
				WriteVector( w, position );
				WriteQuaternion( w, rotation );
				if ( hasScale )
					WriteVector( w, frames[b][f].Scale );
			}
		}

		// Root motion: the change of the Trajectory bone's translation from the previous frame. Frame 0 is zero, so one loop of frames 0..N-1 moves the
		// root by T(N-1) - T(0), the drift the Trajectory bone makes over the cycle (AnimLoader subtracts that drift from the pelvis and IK bones).
		if ( hasRoot )
		{
			WriteVector( w, Vector3.Zero );
			for ( var f = 1; f < count; f++ )
				WriteVector( w, ToEnginePosition( frames[trajectory][f].Translation ) - ToEnginePosition( frames[trajectory][f - 1].Translation ) );
		}
	}

	/// <summary>
	/// The local transform of rig bone <paramref name="b"/> at frame <paramref name="f"/> in engine space, exactly as AnimLoader.Load builds it (AnimLoader.cs lines 84-96):
	/// the root (no parent) keeps its bind pose, a bone without keys keeps its bind value, and every bone one level below the root loses the Trajectory bone's translation
	/// (the forward motion baked into the pelvis and IK bones) when the Trajectory has more than one position key.
	/// </summary>
	static void Local( W2Rig rig, DecodedAnimation data, BoneFrame[][] frames, int trajectory, int b, int f, out Vector3 position, out Quaternion rotation )
	{
		var bone = frames[b][f];
		var local = rig.LocalBind[b];
		var animated = rig.Parents[b] >= 0;
		var translation = animated && data.Positions[b].Values.Length > 0 ? bone.Translation : local.Translation;
		var raw = animated && data.Orientations[b].Values.Length > 0 ? bone.Rotation : local.Rotation;
		if ( animated && trajectory >= 0 && b != trajectory && rig.Parents[b] >= 0 && rig.Parents[rig.Parents[b]] < 0 && data.Positions[trajectory].Values.Length > 1 )
			translation -= frames[trajectory][f].Translation;

		position = ToEnginePosition( translation );
		rotation = ToEngineRotation( raw );
	}

	static void WriteName( BinaryWriter w, string name )
	{
		var bytes = Encoding.UTF8.GetBytes( name );
		if ( bytes.Length > ushort.MaxValue )
			throw new InvalidDataException( $"name too long: {name.Length} characters" );
		w.Write( (ushort)bytes.Length );
		w.Write( bytes );
	}

	static void WriteVector( BinaryWriter w, Vector3 v )
	{
		w.Write( v.X );
		w.Write( v.Y );
		w.Write( v.Z );
	}

	static void WriteQuaternion( BinaryWriter w, Quaternion q )
	{
		w.Write( q.X );
		w.Write( q.Y );
		w.Write( q.Z );
		w.Write( q.W );
	}

	/// <summary>The clip file of a set that has nothing usable: the header alone (0 bones, 0 clips). <see cref="Parse"/> reads it as an empty set.</summary>
	public static byte[] Empty()
	{
		using var ms = new MemoryStream();
		using ( var w = new BinaryWriter( ms, Encoding.UTF8, leaveOpen: true ) )
		{
			w.Write( Magic );
			w.Write( Version );
			w.Write( (ushort)0 );
			w.Write( (uint)0 );
			w.Write( (uint)0 );
		}

		return ms.ToArray();
	}

	/// <summary>Parses a clip file (the bytes <see cref="Build"/> wrote) into flat arrays.</summary>
	public static ClipSet Parse( byte[] data )
	{
		using var ms = new MemoryStream( data, false );
		using var r = new BinaryReader( ms, Encoding.UTF8, leaveOpen: true );
		try
		{
			if ( r.ReadUInt32() != Magic )
				throw new InvalidDataException( "not a TW3C clip file" );
			var version = r.ReadUInt16();
			if ( version != Version )
				throw new InvalidDataException( $"clip file version {version}, expected {Version}" );
			r.ReadUInt16();

			var boneCount = checked((int)r.ReadUInt32());
			var clipCount = checked((int)r.ReadUInt32());
			// An empty set (Empty) has no bones and no clips; clips need a rig.
			if ( boneCount < 0 || boneCount > 4096 || clipCount < 0 || clipCount > 100_000 || ( boneCount == 0 && clipCount > 0 ) )
				throw new InvalidDataException( $"implausible header: {boneCount} bones, {clipCount} clips" );

			var names = new string[boneCount];
			var parents = new int[boneCount];
			for ( var b = 0; b < boneCount; b++ )
			{
				parents[b] = r.ReadInt32();
				names[b] = ReadName( r );
			}

			var bindPosition = new Vector3[boneCount];
			var bindRotation = new Quaternion[boneCount];
			for ( var b = 0; b < boneCount; b++ )
			{
				bindPosition[b] = ReadVector( r );
				bindRotation[b] = ReadQuaternion( r );
			}

			var clips = new List<Clip>( clipCount );
			for ( var c = 0; c < clipCount; c++ )
			{
				var name = ReadName( r );
				var duration = r.ReadSingle();
				var dt = r.ReadSingle();
				var fps = r.ReadSingle();
				var frames = checked((int)r.ReadUInt32());
				var flags = r.ReadUInt32();
				if ( frames <= 0 || frames > 1_000_000 )
					throw new InvalidDataException( $"clip {name}: {frames} frames" );

				var positions = new float[frames * boneCount * 3];
				var rotations = new float[frames * boneCount * 4];
				var scales = (flags & FlagScale) != 0 ? new float[frames * boneCount * 3] : null;
				for ( var f = 0; f < frames; f++ )
				{
					for ( var b = 0; b < boneCount; b++ )
					{
						var p = (f * boneCount + b) * 3;
						var q = (f * boneCount + b) * 4;
						positions[p] = r.ReadSingle();
						positions[p + 1] = r.ReadSingle();
						positions[p + 2] = r.ReadSingle();
						rotations[q] = r.ReadSingle();
						rotations[q + 1] = r.ReadSingle();
						rotations[q + 2] = r.ReadSingle();
						rotations[q + 3] = r.ReadSingle();
						if ( scales is not null )
						{
							scales[p] = r.ReadSingle();
							scales[p + 1] = r.ReadSingle();
							scales[p + 2] = r.ReadSingle();
						}
					}
				}

				float[]? root = null;
				if ( (flags & FlagRoot) != 0 )
				{
					root = new float[frames * 3];
					for ( var i = 0; i < root.Length; i++ )
						root[i] = r.ReadSingle();
				}

				clips.Add( new ClipData.Clip( name, duration, dt, fps, frames, flags, positions, rotations, scales, root ) );
			}

			if ( ms.Position != ms.Length )
				throw new InvalidDataException( $"{ms.Length - ms.Position} bytes after the last clip" );

			return new ClipSet( names, parents, bindPosition, bindRotation, clips );
		}
		catch ( EndOfStreamException )
		{
			throw new InvalidDataException( "truncated clip file" );
		}
	}

	static string ReadName( BinaryReader r )
	{
		var length = r.ReadUInt16();
		return Encoding.UTF8.GetString( r.ReadBytes( length ) );
	}

	static Vector3 ReadVector( BinaryReader r ) => new Vector3( r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );

	static Quaternion ReadQuaternion( BinaryReader r ) => new Quaternion( r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle() );

	/// <summary>One clip of a parsed file. Position and rotation arrays are [frame][bone] flattened (3 and 4 floats per entry).</summary>
	public sealed class Clip
	{
		public Clip( string name, float duration, float dt, float fps, int frameCount, uint flags, float[] positions, float[] rotations, float[]? scales, float[]? rootDelta )
		{
			Name = name;
			Duration = duration;
			Dt = dt;
			Fps = fps;
			FrameCount = frameCount;
			Flags = flags;
			Positions = positions;
			Rotations = rotations;
			Scales = scales;
			RootDelta = rootDelta;
		}

		public string Name { get; }
		/// <summary>Seconds (the set's duration).</summary>
		public float Duration { get; }
		/// <summary>Seconds per frame (the spacing the frames were sampled at).</summary>
		public float Dt { get; }
		public float Fps { get; }
		public int FrameCount { get; }
		public uint Flags { get; }
		public float[] Positions { get; }
		public float[] Rotations { get; }
		/// <summary>Raw scale per frame and bone (3 floats), or null without <see cref="ClipData.FlagScale"/>.</summary>
		public float[]? Scales { get; }
		/// <summary>Per frame: the change of the Trajectory translation since the previous frame (3 floats), or null without <see cref="ClipData.FlagRoot"/>.</summary>
		public float[]? RootDelta { get; }
	}

	/// <summary>A parsed clip file.</summary>
	public sealed class ClipSet
	{
		public ClipSet( string[] boneNames, int[] parents, Vector3[] bindPosition, Quaternion[] bindRotation, List<Clip> clips )
		{
			BoneNames = boneNames;
			Parents = parents;
			BindPosition = bindPosition;
			BindRotation = bindRotation;
			Clips = clips;
		}

		public string[] BoneNames { get; }
		/// <summary>Engine index of each bone's parent, -1 for the root. Always smaller than the bone's own index.</summary>
		public int[] Parents { get; }
		public Vector3[] BindPosition { get; }
		public Quaternion[] BindRotation { get; }
		public List<Clip> Clips { get; }
	}
}
