using Tw3.CR2W;

namespace Tw3.Formats;

using Quaternion = System.Numerics.Quaternion;
using Vector3 = System.Numerics.Vector3;

/// <summary>How the orientation tracks of one animation buffer are packed (<c>orientationCompressionMethod</c>; the field is absent for <see cref="PackIn64bitsW"/>).</summary>
public enum AnimOrientationMethod
{
	/// <summary>Four little-endian u16 (x, y, z, w), each (value - 32768) / 32768. Eight bytes per key. This is the default (field absent).</summary>
	PackIn64bitsW,
	/// <summary>Four 12-bit fields (x, y, z, w) read most significant bit first from six bytes, each (value - 2048) / 2048.</summary>
	PackIn48bitsW,
	/// <summary>Three components stored like a position (x, y, z); w is rebuilt from unit length and its sign sits in the lowest bit of the third stored value.</summary>
	AsFloatXyzSignedWInLastBit,
}

/// <summary>What the animation's streamed part (the deferred buffer, addressed after the inline data) turned out to be.</summary>
public enum AnimStreamState
{
	/// <summary>No track points behind the inline data.</summary>
	NotStreamed,
	/// <summary>Tracks point into a deferred buffer and its orientation keys are unit quaternions.</summary>
	Valid,
	/// <summary>Tracks point behind the inline data but the animation has no deferred buffer (the streamed part is not in the install). The fallback poses are used.</summary>
	Missing,
	/// <summary>A deferred buffer exists but it does not hold track data (zero-filled or serialized property records), so most streamed orientation keys are not unit quaternions. The fallback poses are used.</summary>
	Unusable,
}

/// <summary>One track (position, orientation or scale of one bone): how it is stored and where.</summary>
/// <param name="Compression">0 = 32-bit floats, 1 = 24-bit (top three bytes of a float), 2 = 16-bit (top half of a float).</param>
/// <param name="NumFrames">Number of keys; 1 means constant. Key i sits at time min( i * Dt, animation duration ).</param>
public readonly record struct AnimTrack( int Compression, int NumFrames, int Address, int AddressFallback, float Dt );

public readonly record struct AnimBoneTrack( AnimTrack Position, AnimTrack Orientation, AnimTrack Scale );

/// <summary>Keys of one track with their times in seconds.</summary>
public sealed record TrackKeys<T>( float[] Times, T[] Values );

/// <summary>Local transform of a bone at one frame.</summary>
public readonly record struct BoneFrame( Vector3 Translation, Quaternion Rotation, Vector3 Scale );

/// <summary>Decoded keys of every bone of one animation (a bone may have no keys for a track: then use identity, zero and one).</summary>
public sealed class DecodedAnimation
{
	public required float Duration { get; init; }
	public required float Dt { get; init; }
	public required int NumFrames { get; init; }
	public required TrackKeys<Vector3>[] Positions { get; init; }
	public required TrackKeys<Quaternion>[] Orientations { get; init; }
	public required TrackKeys<Vector3>[] Scales { get; init; }
	/// <summary>The animation's float tracks (facial animation weights; empty for body animations), one scalar track each.</summary>
	public TrackKeys<float>[] FloatTracks { get; init; } = Array.Empty<TrackKeys<float>>();
	/// <summary>How the streamed part of the animation was handled.</summary>
	public AnimStreamState Stream { get; init; } = AnimStreamState.NotStreamed;
	/// <summary>Tracks (bone and float tracks) that were not read from the streamed part but replaced by their single fallback pose key (<see cref="AnimStreamState.Missing"/> and <see cref="AnimStreamState.Unusable"/>).</summary>
	public int FallbackTracks { get; init; }
	/// <summary>Tracks that had to be left empty because even the fallback pose was not available.</summary>
	public int EmptyTracks { get; init; }
	public int BoneCount => Positions.Length;

	/// <summary>Local transform of a bone at a time (linear for position and scale, spherical for rotation).</summary>
	public BoneFrame Sample( int bone, float time )
	{
		return new BoneFrame( Sampler.Lerp( Positions[bone], time, Vector3.Zero ), Sampler.Slerp( Orientations[bone], time ), Sampler.Lerp( Scales[bone], time, Vector3.One ) );
	}

	/// <summary>All bones at every frame of the animation (<see cref="NumFrames"/> frames spaced <see cref="Dt"/> apart): result[bone][frame].</summary>
	public BoneFrame[][] Resample()
	{
		var result = new BoneFrame[BoneCount][];
		for ( var b = 0; b < result.Length; b++ )
		{
			result[b] = new BoneFrame[NumFrames];
			for ( var f = 0; f < NumFrames; f++ )
				result[b][f] = Sample( b, Math.Min( f * Dt, Duration ) );
		}

		return result;
	}

	static class Sampler
	{
		static (int a, int b, float t) Find( float[] times, float time )
		{
			if ( times.Length == 1 || time <= times[0] ) return (0, 0, 0);
			var last = times.Length - 1;
			if ( time >= times[last] ) return (last, last, 0);
			var lo = 0;
			var hi = last;
			while ( hi - lo > 1 )
			{
				var mid = (lo + hi) / 2;
				if ( times[mid] <= time ) lo = mid; else hi = mid;
			}

			var span = times[hi] - times[lo];
			return (lo, hi, span > 0 ? (time - times[lo]) / span : 0);
		}

		public static Vector3 Lerp( TrackKeys<Vector3> keys, float time, Vector3 fallback )
		{
			if ( keys.Values.Length == 0 ) return fallback;
			var (a, b, t) = Find( keys.Times, time );
			return Vector3.Lerp( keys.Values[a], keys.Values[b], t );
		}

		public static Quaternion Slerp( TrackKeys<Quaternion> keys, float time )
		{
			if ( keys.Values.Length == 0 ) return Quaternion.Identity;
			var (a, b, t) = Find( keys.Times, time );
			return Quaternion.Normalize( Quaternion.Slerp( keys.Values[a], keys.Values[b], t ) );
		}
	}
}

/// <summary>One animation of a set. Cheap to hold: the buffer is only decoded by <see cref="Decode"/>.</summary>
public sealed class W2Animation
{
	readonly Cr2wFile _file;
	readonly int _bufferChunk;

	public string Name { get; }
	public float FramesPerSecond { get; }
	public float Duration { get; }

	internal W2Animation( Cr2wFile file, string name, float fps, float duration, int bufferChunk )
	{
		_file = file;
		Name = name;
		FramesPerSecond = fps;
		Duration = duration;
		_bufferChunk = bufferChunk;
	}

	static long Num( Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Integer ?? 0;
	static float Real( Cr2wStruct s, string name ) => (float)((s.Get( name ) as Cr2wScalar)?.Real ?? 0);

	/// <summary>The animation buffer's structure, or null if the animation has no bitwise-compressed buffer.</summary>
	Cr2wStruct? ReadBuffer()
	{
		if ( _bufferChunk < 0 || _bufferChunk >= _file.Chunks.Count || _file.Chunks[_bufferChunk].TypeName != "CAnimationBufferBitwiseCompressed" ) return null;
		return Cr2wReader.ReadChunk( _file, _file.Chunks[_bufferChunk], out _ );
	}

	/// <summary>Number of frames of the animation (the buffer's <c>numFrames</c>), or 0 without a buffer.</summary>
	public int FrameCount => ReadBuffer() is { } b ? (int)Num( b, "numFrames" ) : 0;
	public int BoneCount => ReadBuffer()?.Get<Cr2wArray>( "bones" )?.Items.Count ?? 0;

	/// <summary>
	/// Decodes every track. <paramref name="readDeferredBuffer"/> receives the buffer index to read (the <c>Index</c> of the file's buffer entry, i.e. the n of
	/// <c>&lt;set path&gt;.&lt;n&gt;.buffer</c>) and returns that file's bytes; it is only called when the animation keeps its data in a deferred buffer.
	/// If the streamed part is absent or not track data (see <see cref="AnimStreamState"/>) the tracks that live in it get their one-key fallback pose from <c>fallbackData</c>.
	/// <paramref name="normalize"/> false keeps the raw decoded quaternion length (used to verify unit length).
	/// </summary>
	public DecodedAnimation Decode( Func<int, byte[]> readDeferredBuffer, bool normalize = true )
	{
		var b = ReadBuffer() ?? throw new InvalidDataException( $"animation '{Name}' has no bitwise-compressed buffer" );
		var data = LoadData( b, readDeferredBuffer );
		var inlineLength = b.Get<Cr2wArray>( "data" )?.Items.Count ?? 0;
		var method = ReadMethod( b );
		var tracks = ReadTracks( b );
		var floatTracks = ReadFloatTracks( b );
		var duration = Real( b, "duration" );
		var stream = ClassifyStream( data, inlineLength, tracks, method );
		var useFallback = stream is AnimStreamState.Missing or AnimStreamState.Unusable;
		var fallbackSpace = useFallback ? LoadFallbackSpace( b, data, inlineLength ) : data;
		var fallbackTracks = 0;
		var emptyTracks = 0;
		var animationDuration = duration > 0 ? duration : Duration;
		var positions = new TrackKeys<Vector3>[tracks.Length];
		var orientations = new TrackKeys<Quaternion>[tracks.Length];
		var scales = new TrackKeys<Vector3>[tracks.Length];
		var floats = new TrackKeys<float>[floatTracks.Length];

		// A track that lives in the streamed part is replaced by its first key from the fallback pose block when the streamed part cannot be used.
		T Read<T>( AnimTrack t, Func<byte[], AnimTrack, T> decode, T empty )
		{
			if ( !useFallback || t.NumFrames <= 0 || t.Address < inlineLength ) return decode( data, t );
			fallbackTracks++;
			try { return decode( fallbackSpace, t with { NumFrames = 1, Address = t.AddressFallback } ); }
			catch ( InvalidDataException ) { emptyTracks++; return empty; }
		}

		var noVectors = new TrackKeys<Vector3>( Array.Empty<float>(), Array.Empty<Vector3>() );
		var noRotations = new TrackKeys<Quaternion>( Array.Empty<float>(), Array.Empty<Quaternion>() );
		var noFloats = new TrackKeys<float>( Array.Empty<float>(), Array.Empty<float>() );
		for ( var i = 0; i < tracks.Length; i++ )
		{
			positions[i] = Read( tracks[i].Position, ( d, t ) => DecodeVectors( d, t, animationDuration ), noVectors );
			scales[i] = Read( tracks[i].Scale, ( d, t ) => DecodeVectors( d, t, animationDuration ), noVectors );
			orientations[i] = Read( tracks[i].Orientation, ( d, t ) => DecodeOrientations( d, t, method, animationDuration, normalize ), noRotations );
		}

		const int floatBase = 0; // float track addresses share the bone tracks' address space
		for ( var i = 0; i < floatTracks.Length; i++ )
			floats[i] = Read( floatTracks[i], ( d, t ) => DecodeFloats( d, t, floatBase, animationDuration ), noFloats );

		return new DecodedAnimation
		{
			Duration = animationDuration, Dt = Real( b, "dt" ), NumFrames = (int)Num( b, "numFrames" ), Positions = positions, Orientations = orientations, Scales = scales,
			FloatTracks = floats, Stream = stream, FallbackTracks = fallbackTracks, EmptyTracks = emptyTracks,
		};
	}

	/// <summary>The inline data followed by the <c>fallbackData</c> block: the address space that <c>dataAddrFallback</c> indexes (one key per streamed track).</summary>
	static byte[] LoadFallbackSpace( Cr2wStruct b, byte[] data, int inlineLength )
	{
		var items = b.Get<Cr2wArray>( "fallbackData" )?.Items;
		var space = new byte[inlineLength + (items?.Count ?? 0)];
		Array.Copy( data, space, Math.Min( inlineLength, data.Length ) );
		for ( var i = 0; items is not null && i < items.Count; i++ ) space[inlineLength + i] = (byte)((Cr2wScalar)items[i]).Integer;
		return space;
	}

	/// <summary>
	/// Decides whether the streamed part (everything behind the inline data) can be trusted. In the install the deferred buffer of nine animations is not track data (three are all zero bytes,
	/// six hold serialized property records of unrelated tracks) and two animations have no deferred buffer at all; every streamed orientation track of those fails the unit-length test,
	/// while no other animation has more than a minority of streamed orientation tracks off unit length.
	/// </summary>
	static AnimStreamState ClassifyStream( byte[] data, int inlineLength, AnimBoneTrack[] tracks, AnimOrientationMethod method )
	{
		var streamedOrientations = new HashSet<AnimTrack>();
		var anyStreamed = false;
		foreach ( var t in tracks )
		{
			foreach ( var x in new[] { t.Position, t.Orientation, t.Scale } )
				if ( x.NumFrames > 0 && x.Address >= inlineLength ) anyStreamed = true;
			if ( t.Orientation.NumFrames > 0 && t.Orientation.Address >= inlineLength ) streamedOrientations.Add( t.Orientation with { AddressFallback = 0, Dt = 0 } );
		}

		if ( !anyStreamed ) return AnimStreamState.NotStreamed;
		if ( data.Length <= inlineLength ) return AnimStreamState.Missing;

		var failing = 0;
		foreach ( var t in streamedOrientations )
		{
			try
			{
				if ( DecodeOrientations( data, t, method, 0, false ).Values.Any( q => !(Math.Abs( q.Length() - 1 ) <= 0.1f) ) ) failing++;
			}
			catch ( InvalidDataException ) { failing++; }
		}

		return failing > 0 && failing * 2 >= streamedOrientations.Count ? AnimStreamState.Unusable : AnimStreamState.Valid;
	}

	/// <summary>The float tracks of the animation (facial weights), as listed in the buffer's <c>tracks</c> array.</summary>
	public AnimTrack[] ReadFloatTrackTable() => ReadBuffer() is { } b ? ReadFloatTracks( b ) : Array.Empty<AnimTrack>();

	/// <summary>Decodes a float track whose address counts from <paramref name="start"/> (0: same address space as the bone tracks).</summary>
	public static TrackKeys<float> DecodeFloats( byte[] data, AnimTrack t, int start, float duration )
	{
		if ( t.NumFrames <= 0 ) return new TrackKeys<float>( Array.Empty<float>(), Array.Empty<float>() );
		var size = t.Compression switch { 0 => 4, 1 => 3, 2 => 2, _ => -1 };
		if ( size < 0 ) throw new InvalidDataException( $"unsupported compression {t.Compression}" );
		if ( start + (long)t.Address + (long)size * t.NumFrames > data.Length ) throw new InvalidDataException( $"float track at {start + t.Address} leaves the {data.Length} data bytes" );
		var values = new float[t.NumFrames];
		for ( var i = 0; i < values.Length; i++ ) values[i] = ReadComponent( data, start + t.Address + i * size, t.Compression, out _ );
		return new TrackKeys<float>( KeyTimes( t, duration ), values );
	}

	/// <summary>
	/// Counts property-header lookalikes (u16 name, u16 type, u32 size 8) in the first 512 bytes at <paramref name="start"/>. The streamed part of a few animations does not hold track data but
	/// serialized property records of another animation's tracks (such a header is e.g. <c>dataAddr</c> with a u32 value); real track bytes give no or almost no matches.
	/// </summary>
	public static int CountPropertyHeaders( byte[] data, int start )
	{
		var count = 0;
		var end = Math.Min( data.Length - 8, start + 512 );
		for ( var p = Math.Max( 0, start ); p < end; p++ )
			if ( data[p] != 0 && data[p + 1] == 0 && data[p + 2] != 0 && data[p + 3] == 0 && data[p + 4] == 8 && data[p + 5] == 0 && data[p + 6] == 0 && data[p + 7] == 0 )
				count++;
		return count;
	}

	/// <summary>The raw track table of the animation (no data is decoded).</summary>
	public AnimBoneTrack[] ReadTrackTable() => ReadBuffer() is { } b ? ReadTracks( b ) : Array.Empty<AnimBoneTrack>();

	/// <summary>The orientation packing of the animation.</summary>
	public AnimOrientationMethod OrientationMethod => ReadBuffer() is { } b ? ReadMethod( b ) : AnimOrientationMethod.PackIn64bitsW;

	/// <summary>The buffer's <c>version</c> (0, 1 or 2).</summary>
	public int BufferVersion => ReadBuffer() is { } b ? (int)Num( b, "version" ) : -1;

	/// <summary>The <c>fallbackData</c> bytes (the poses used while the streamed part is not loaded), empty if absent.</summary>
	public byte[] ReadFallbackData() => ReadBuffer() is { } b && b.Get<Cr2wArray>( "fallbackData" )?.Items is { } items ? items.Select( x => (byte)((Cr2wScalar)x).Integer ).ToArray() : Array.Empty<byte>();

	/// <summary>Sizes of the two parts of the animation data and the buffer's <c>nonStreamableBones</c>.</summary>
	public (int InlineLength, int NonStreamableBones, int DeferredData) ReadSplit() => ReadBuffer() is { } b ? (b.Get<Cr2wArray>( "data" )?.Items.Count ?? 0, (int)Num( b, "nonStreamableBones" ), (int)Num( b, "deferredData" )) : (0, 0, 0);

	/// <summary>The animation's data bytes (inline or from the deferred buffer).</summary>
	public byte[] ReadData( Func<int, byte[]> readDeferredBuffer ) => ReadBuffer() is { } b ? LoadData( b, readDeferredBuffer ) : Array.Empty<byte>();

	byte[] LoadData( Cr2wStruct b, Func<int, byte[]> readDeferredBuffer )
	{
		var items = b.Get<Cr2wArray>( "data" )?.Items;
		var inlineLength = items?.Count ?? 0;
		var deferred = (int)Num( b, "deferredData" );
		byte[] streamed = Array.Empty<byte>();
		if ( deferred > 0 )
		{
			if ( deferred > _file.Buffers.Count ) throw new InvalidDataException( $"deferredData {deferred} but the file has {_file.Buffers.Count} buffers" );
			streamed = readDeferredBuffer( _file.Buffers[deferred - 1].Index );
		}

		// Addresses run over the inline bytes (the non-streamable bones) and then the deferred buffer
		var bytes = new byte[inlineLength + streamed.Length];
		for ( var i = 0; i < inlineLength; i++ ) bytes[i] = (byte)((Cr2wScalar)items![i]).Integer;
		streamed.CopyTo( bytes, inlineLength );
		return bytes;
	}

	static AnimOrientationMethod ReadMethod( Cr2wStruct b )
	{
		var text = (b.Get( "orientationCompressionMethod" ) as Cr2wScalar)?.Text;
		return text switch
		{
			null => AnimOrientationMethod.PackIn64bitsW,
			"ABOCM_PackIn64bitsW" => AnimOrientationMethod.PackIn64bitsW,
			"ABOCM_PackIn48bitsW" => AnimOrientationMethod.PackIn48bitsW,
			"ABOCM_AsFloat_XYZSignedWInLastBit" => AnimOrientationMethod.AsFloatXyzSignedWInLastBit,
			_ => throw new InvalidDataException( $"unknown orientation method {text}" ),
		};
	}

	static AnimTrack Track( Cr2wStruct? t ) => t is null ? default : new AnimTrack( (int)Num( t, "compression" ), (int)Num( t, "numFrames" ), (int)Num( t, "dataAddr" ), (int)Num( t, "dataAddrFallback" ), Real( t, "dt" ) );

	static AnimTrack[] ReadFloatTracks( Cr2wStruct b )
	{
		var items = b.Get<Cr2wArray>( "tracks" )?.Items;
		if ( items is null ) return Array.Empty<AnimTrack>();
		var result = new AnimTrack[items.Count];
		for ( var i = 0; i < result.Length; i++ ) result[i] = Track( (Cr2wStruct)items[i] );
		return result;
	}

	static AnimBoneTrack[] ReadTracks( Cr2wStruct b )
	{
		var bones = b.Get<Cr2wArray>( "bones" )?.Items;
		if ( bones is null ) return Array.Empty<AnimBoneTrack>();
		var result = new AnimBoneTrack[bones.Count];
		for ( var i = 0; i < result.Length; i++ )
		{
			var bone = (Cr2wStruct)bones[i];
			result[i] = new AnimBoneTrack( Track( bone.Get<Cr2wStruct>( "position" ) ), Track( bone.Get<Cr2wStruct>( "orientation" ) ), Track( bone.Get<Cr2wStruct>( "scale" ) ) );
		}

		return result;
	}

	/// <summary>Bytes per key of a position or scale track (three values), or -1 for an unknown compression.</summary>
	public static int VectorKeySize( int compression ) => compression switch { 0 => 12, 1 => 9, 2 => 6, _ => -1 };

	/// <summary>Bytes per key of an orientation track, or -1 for an unknown combination.</summary>
	public static int OrientationKeySize( AnimOrientationMethod method, int compression ) => method switch
	{
		AnimOrientationMethod.PackIn64bitsW => compression == 0 ? 8 : -1,
		AnimOrientationMethod.PackIn48bitsW => compression == 0 ? 6 : -1,
		_ => VectorKeySize( compression ),
	};

	static float[] KeyTimes( AnimTrack t, float duration )
	{
		var times = new float[t.NumFrames];
		for ( var i = 0; i < times.Length; i++ ) times[i] = Math.Min( i * t.Dt, duration );
		return times;
	}

	static float ReadComponent( byte[] data, int offset, int compression, out int lowBit )
	{
		uint bits;
		switch ( compression )
		{
			case 0: bits = BitConverter.ToUInt32( data, offset ); lowBit = (int)(bits & 1); return BitConverter.UInt32BitsToSingle( bits );
			case 1: bits = (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16); lowBit = (int)(bits & 1); return BitConverter.UInt32BitsToSingle( bits << 8 );
			default: bits = BitConverter.ToUInt16( data, offset ); lowBit = (int)(bits & 1); return BitConverter.UInt32BitsToSingle( bits << 16 );
		}
	}

	static Vector3 ReadVector( byte[] data, int offset, int compression, out int lowBitOfLast )
	{
		var step = compression switch { 0 => 4, 1 => 3, _ => 2 };
		var x = ReadComponent( data, offset, compression, out _ );
		var y = ReadComponent( data, offset + step, compression, out _ );
		var z = ReadComponent( data, offset + step * 2, compression, out lowBitOfLast );
		return new Vector3( x, y, z );
	}

	static void CheckRange( byte[] data, AnimTrack t, int keySize )
	{
		if ( keySize < 0 ) throw new InvalidDataException( $"unsupported compression {t.Compression}" );
		if ( t.Address < 0 || (long)t.Address + (long)keySize * t.NumFrames > data.Length ) throw new InvalidDataException( $"track at {t.Address} ({t.NumFrames} x {keySize} bytes) leaves the {data.Length} data bytes" );
	}

	/// <summary>Decodes a position or scale track.</summary>
	public static TrackKeys<Vector3> DecodeVectors( byte[] data, AnimTrack t, float duration )
	{
		if ( t.NumFrames <= 0 ) return new TrackKeys<Vector3>( Array.Empty<float>(), Array.Empty<Vector3>() );
		var size = VectorKeySize( t.Compression );
		CheckRange( data, t, size );
		var values = new Vector3[t.NumFrames];
		for ( var i = 0; i < values.Length; i++ ) values[i] = ReadVector( data, t.Address + i * size, t.Compression, out _ );
		return new TrackKeys<Vector3>( KeyTimes( t, duration ), values );
	}

	/// <summary>Decodes an orientation track (<paramref name="normalize"/> false keeps the raw decoded length, which is how unit length is verified).</summary>
	public static TrackKeys<Quaternion> DecodeOrientations( byte[] data, AnimTrack t, AnimOrientationMethod method, float duration, bool normalize = true )
	{
		if ( t.NumFrames <= 0 ) return new TrackKeys<Quaternion>( Array.Empty<float>(), Array.Empty<Quaternion>() );
		var size = OrientationKeySize( method, t.Compression );
		CheckRange( data, t, size );
		var values = new Quaternion[t.NumFrames];
		for ( var i = 0; i < values.Length; i++ )
		{
			var o = t.Address + i * size;
			if ( method != AnimOrientationMethod.AsFloatXyzSignedWInLastBit && IsZero( data, o, size ) )
			{
				values[i] = Quaternion.Identity; // all-zero packed bytes would decode to (-1, -1, -1, -1): an unset key, which is read as no rotation
				continue;
			}

			switch ( method )
			{
				case AnimOrientationMethod.PackIn64bitsW:
					values[i] = new Quaternion( Unpack16( data, o ), Unpack16( data, o + 2 ), Unpack16( data, o + 4 ), Unpack16( data, o + 6 ) );
					break;
				case AnimOrientationMethod.PackIn48bitsW:
					{
						ulong v = 0;
						for ( var k = 0; k < 6; k++ ) v = v << 8 | data[o + k];
						values[i] = new Quaternion( Unpack12( v >> 36 ), Unpack12( v >> 24 ), Unpack12( v >> 12 ), Unpack12( v ) );
						break;
					}
				default:
					{
						var v = ReadVector( data, o, t.Compression, out var sign );
						var w = MathF.Sqrt( MathF.Max( 0, 1 - v.LengthSquared() ) );
						values[i] = new Quaternion( v.X, v.Y, v.Z, sign != 0 ? -w : w );
						break;
					}
			}

			if ( normalize ) values[i] = Quaternion.Normalize( values[i] );
		}

		return new TrackKeys<Quaternion>( KeyTimes( t, duration ), values );
	}

	static bool IsZero( byte[] d, int o, int size )
	{
		for ( var k = 0; k < size; k++ ) if ( d[o + k] != 0 ) return false;
		return true;
	}

	static float Unpack16( byte[] d, int o ) => (BitConverter.ToUInt16( d, o ) - 32768) / 32768f;
	static float Unpack12( ulong v ) => ((int)(v & 0xFFF) - 2048) / 2048f;
}

/// <summary>
/// A cooked <c>.w2anims</c> (CSkeletalAnimationSet): a list of animations, each with a bitwise-compressed buffer of per-bone tracks.
/// Layouts checked on real files by <c>Tw3.Tool anim-verify</c> (see docs\FORMATS.md).
/// </summary>
public sealed class W2Anims
{
	public IReadOnlyList<W2Animation> Animations { get; }

	W2Anims( List<W2Animation> animations ) => Animations = animations;

	/// <summary>
	/// Names of the float tracks (facial weights) that a mimic animation's <see cref="DecodedAnimation.FloatTracks"/> index, read from a face definition (<c>.w3fac</c>, CMimicFace): the <c>tracks</c> of its
	/// float-track skeleton. All 301 faces list the same 148 names; mimic animations carry the first 145 (some 148). The index-to-name mapping is assumed (count and bone count match), not value-tested.
	/// </summary>
	public static IReadOnlyList<string> ReadFloatTrackNames( byte[] w3fac )
	{
		var file = Cr2wFile.Parse( w3fac );
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName != "CSkeleton" ) continue;
			var skeleton = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
			if ( skeleton.Get<Cr2wArray>( "tracks" ) is not { } tracks ) continue;
			return tracks.Items.Select( t => (((Cr2wStruct)t).Get( "name" ) as Cr2wScalar)?.Text ?? "" ).ToList();
		}

		return Array.Empty<string>();
	}

	public static W2Anims Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var list = new List<W2Animation>();
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName != "CSkeletalAnimation" ) continue;
			var a = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
			var name = (a.Get( "name" ) as Cr2wScalar)?.Text ?? "";
			var fps = (float)((a.Get( "framesPerSecond" ) as Cr2wScalar)?.Real ?? 0);
			var duration = (float)((a.Get( "duration" ) as Cr2wScalar)?.Real ?? 0);
			var buffer = (int)((a.Get( "animBuffer" ) as Cr2wScalar)?.Integer ?? 0) - 1;
			list.Add( new W2Animation( file, name, fps, duration, buffer ) );
		}

		return new W2Anims( list );
	}
}
