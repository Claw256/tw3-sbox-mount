using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>Decoded facial mimic definition from a <c>.w3fac</c> (<c>CMimicFace</c>) file.</summary>
public sealed class W3FaceData
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = false,
	};

	/// <summary>Number of bones in <c>mimicSkeleton</c>.</summary>
	public int BoneCount { get; }

	/// <summary>Bone names from <c>mimicSkeleton</c>.</summary>
	public IReadOnlyList<string> BoneNames { get; }

	/// <summary>Float track names from <c>floatTrackSkeleton</c> (148 standard facial weight tracks).</summary>
	public IReadOnlyList<string> TrackNames { get; }

	/// <summary>Number of bone mimic poses in <c>mimicPoses</c> (129 in retail faces).</summary>
	public int MimicPoseCount { get; }

	/// <summary>Named viseme/track poses from <c>mimicTrackPoses</c> (when present).</summary>
	public IReadOnlyList<string> MimicPoseNames { get; }

	/// <summary>Number of bone indices in <c>mapping</c>.</summary>
	public int MappingCount { get; }

	/// <summary>Neck bone index in <c>mimicSkeleton</c>.</summary>
	public int NeckIndex { get; }

	/// <summary>Head bone index in <c>mimicSkeleton</c>.</summary>
	public int HeadIndex { get; }

	/// <summary>Number of <c>normalBlendAreas</c> rects.</summary>
	public int NormalBlendAreaCount { get; }

	internal W3FaceData(
		int boneCount,
		IReadOnlyList<string> boneNames,
		IReadOnlyList<string> trackNames,
		int mimicPoseCount,
		IReadOnlyList<string> mimicPoseNames,
		int mappingCount,
		int neckIndex,
		int headIndex,
		int normalBlendAreaCount )
	{
		BoneCount = boneCount;
		BoneNames = boneNames;
		TrackNames = trackNames;
		MimicPoseCount = mimicPoseCount;
		MimicPoseNames = mimicPoseNames;
		MappingCount = mappingCount;
		NeckIndex = neckIndex;
		HeadIndex = headIndex;
		NormalBlendAreaCount = normalBlendAreaCount;
	}

	/// <summary>Serializes this face definition to compact camelCase JSON.</summary>
	public string ToJson() => JsonSerializer.Serialize( this, JsonOptions );
}

/// <summary>One decoded float track curve from a <c>.w3speech</c> lipsync animation.</summary>
public sealed record W3LipsyncTrack(
	int TrackIndex,
	string? Name,
	int Compression,
	int NumFrames,
	float Dt,
	float[] Times,
	float[] Values );

/// <summary>Decoded lipsync animation from a <c>.w3speech</c> paired payload or CR2W <c>CSkeletalAnimation</c>.</summary>
public sealed class W3LipsyncData
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = false,
	};

	public float Duration { get; }
	public float FramesPerSecond { get; }
	public int NumFrames { get; }
	public float Dt { get; }
	public int BoneCount { get; }
	public int FloatTrackCount { get; }
	public int ActiveTrackCount { get; }
	public IReadOnlyList<W3LipsyncTrack> FloatTracks { get; }

	internal W3LipsyncData(
		float duration,
		float framesPerSecond,
		int numFrames,
		float dt,
		int boneCount,
		int floatTrackCount,
		int activeTrackCount,
		IReadOnlyList<W3LipsyncTrack> floatTracks )
	{
		Duration = duration;
		FramesPerSecond = framesPerSecond;
		NumFrames = numFrames;
		Dt = dt;
		BoneCount = boneCount;
		FloatTrackCount = floatTrackCount;
		ActiveTrackCount = activeTrackCount;
		FloatTracks = floatTracks;
	}

	/// <summary>
	/// Serializes this lipsync animation to compact camelCase JSON.
	/// Optionally attaches <paramref name="trackNames"/> (e.g. from a <c>.w3fac</c>) and can include only active tracks
	/// (tracks with &gt;1 keyframe or non-zero weight) to keep JSON payloads concise.
	/// </summary>
	public string ToJson( IReadOnlyList<string>? trackNames = null, bool activeTracksOnly = true )
	{
		var tracks = new List<W3LipsyncTrack>( activeTracksOnly ? ActiveTrackCount : FloatTracks.Count );
		foreach ( var t in FloatTracks )
		{
			var isActive = t.NumFrames > 1 || (t.Values.Length == 1 && t.Values[0] != 0f);
			if ( activeTracksOnly && !isActive )
				continue;

			var name = t.Name;
			if ( name is null && trackNames is not null && t.TrackIndex >= 0 && t.TrackIndex < trackNames.Count )
				name = trackNames[t.TrackIndex];

			tracks.Add( name != t.Name ? t with { Name = name } : t );
		}

		return JsonSerializer.Serialize( new
		{
			duration = Duration,
			framesPerSecond = FramesPerSecond,
			numFrames = NumFrames,
			dt = Dt,
			boneCount = BoneCount,
			floatTrackCount = FloatTrackCount,
			activeTrackCount = ActiveTrackCount,
			floatTracks = tracks,
		}, JsonOptions );
	}
}

/// <summary>
/// Parsers for The Witcher 3 facial mimic definitions (<c>.w3fac</c> <c>CMimicFace</c>) and
/// paired voice-over lipsync payloads from <c>.w3speech</c> archives.
/// </summary>
public static class W3Facial
{
	/// <summary>Parses a <c>.w3fac</c> (<c>CMimicFace</c>) CR2W file.</summary>
	public static W3FaceData ParseFace( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var faceIndex = -1;
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName == "CMimicFace" )
			{
				faceIndex = i;
				break;
			}
		}

		if ( faceIndex < 0 )
			throw new InvalidDataException( "Not a CMimicFace (.w3fac)" );

		var face = Cr2wReader.ReadChunk( file, file.Chunks[faceIndex], out _ );

		var mimicSkelIdx = (int)((face.Get( "mimicSkeleton" ) as Cr2wScalar)?.Integer ?? 0) - 1;
		var floatSkelIdx = (int)((face.Get( "floatTrackSkeleton" ) as Cr2wScalar)?.Integer ?? 0) - 1;

		var boneNames = ReadSkeletonNames( file, mimicSkelIdx, "bones" );
		var trackNames = ReadSkeletonNames( file, floatSkelIdx, "tracks" );

		// Fallback scan if handle was absent
		if ( trackNames.Count == 0 )
		{
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				if ( file.Chunks[i].TypeName != "CSkeleton" )
					continue;
				var names = ReadSkeletonNames( file, i, "tracks" );
				if ( names.Count > 0 )
				{
					trackNames = names;
					break;
				}
			}
		}

		var mimicPoseCount = 0;
		switch ( face.Get( "mimicPoses" ) )
		{
			case Cr2wRaw raw when raw.Bytes.Length >= 4:
				mimicPoseCount = BinaryPrimitives.ReadInt32LittleEndian( raw.Bytes );
				break;
			case Cr2wArray arr:
				mimicPoseCount = arr.Items.Count;
				break;
		}

		var mimicPoseNames = new List<string>();
		if ( face.Get<Cr2wArray>( "mimicTrackPoses" ) is { } trackPoses )
		{
			foreach ( var item in trackPoses.Items )
			{
				if ( item is Cr2wStruct s && s.Get( "name" ) is Cr2wScalar { Text: { Length: > 0 } poseName } )
					mimicPoseNames.Add( poseName );
			}
		}

		var mappingCount = face.Get<Cr2wArray>( "mapping" )?.Items.Count ?? 0;
		var neckIndex = (int)((face.Get( "neckIndex" ) as Cr2wScalar)?.Integer ?? -1);
		var headIndex = (int)((face.Get( "headIndex" ) as Cr2wScalar)?.Integer ?? -1);
		var normalBlendAreaCount = face.Get<Cr2wArray>( "normalBlendAreas" )?.Items.Count ?? 0;

		return new W3FaceData(
			boneNames.Count,
			boneNames,
			trackNames,
			mimicPoseCount,
			mimicPoseNames,
			mappingCount,
			neckIndex,
			headIndex,
			normalBlendAreaCount );
	}

	/// <summary>
	/// Parses a lipsync payload from a <c>.w3speech</c> entry (<c>entry.Cr2wOffset</c>, <c>entry.Cr2wSize</c>)
	/// or a standalone CR2W <c>CSkeletalAnimation</c>.
	///
	/// Retail <c>.w3speech</c> lipsync binary layout (verified across <c>enpc.w3speech</c>):
	/// <code>
	/// float32 fps, float32 duration
	/// packedInt numBones, numBones * (AnimTrack16 position, AnimTrack16 orientation)
	/// packedInt numFloatTracks, numFloatTracks * AnimTrack16 track
	/// packedInt dataLen, byte[dataLen] data
	/// u32 numFrames, float32 dt
	/// </code>
	/// </summary>
	public static W3LipsyncData ParseLipsync( byte[] data )
	{
		if ( data.Length < 12 )
			throw new InvalidDataException( $"Lipsync payload too small ({data.Length} bytes)" );

		// Support CR2W CSkeletalAnimation if encountered (raw or 4-byte length-prefixed)
		if ( Cr2wFile.IsCr2w( data ) )
			return ParseLipsyncCr2w( data );

		if ( data.Length >= 8 && data.AsSpan( 4, 4 ).SequenceEqual( "CR2W"u8 ) )
			return ParseLipsyncCr2w( data[4..] );

		return ParseLipsyncBinary( data );
	}

	static W3LipsyncData ParseLipsyncCr2w( byte[] data )
	{
		var anims = W2Anims.Parse( data );
		if ( anims.Animations.Count == 0 )
			throw new InvalidDataException( "CR2W lipsync payload contains no CSkeletalAnimation" );

		var anim = anims.Animations[0];
		var decoded = anim.Decode( _ => Array.Empty<byte>() );
		var rawTracks = anim.ReadFloatTrackTable();
		var tracks = new List<W3LipsyncTrack>( decoded.FloatTracks.Length );
		var active = 0;

		for ( var i = 0; i < decoded.FloatTracks.Length; i++ )
		{
			var keys = decoded.FloatTracks[i];
			var meta = i < rawTracks.Length ? rawTracks[i] : default;
			var vals = SanitizeFloats( keys.Values );
			if ( keys.Values.Length > 1 || (vals.Length == 1 && vals[0] != 0f) )
				active++;

			tracks.Add( new W3LipsyncTrack( i, null, meta.Compression, keys.Values.Length, meta.Dt, keys.Times, vals ) );
		}

		return new W3LipsyncData(
			decoded.Duration,
			anim.FramesPerSecond,
			decoded.NumFrames,
			decoded.Dt,
			decoded.BoneCount,
			tracks.Count,
			active,
			tracks );
	}

	static W3LipsyncData ParseLipsyncBinary( byte[] data )
	{
		var span = data.AsSpan();
		var fps = BinaryPrimitives.ReadSingleLittleEndian( span );
		var duration = BinaryPrimitives.ReadSingleLittleEndian( span[4..] );
		var pos = 8;

		var numBones = ReadPackedInt( span, ref pos );
		if ( numBones < 0 || pos + (long)numBones * 32 > data.Length )
			throw new InvalidDataException( $"Lipsync invalid numBones={numBones} at offset {pos}" );

		// Skip bone position + orientation tracks (each 16 bytes, 32 bytes per bone)
		pos += numBones * 32;

		var numFloatTracks = ReadPackedInt( span, ref pos );
		if ( numFloatTracks < 0 || pos + (long)numFloatTracks * 16 > data.Length )
			throw new InvalidDataException( $"Lipsync invalid numFloatTracks={numFloatTracks} at offset {pos}" );

		var trackSpecs = new AnimTrack[numFloatTracks];
		for ( var i = 0; i < numFloatTracks; i++ )
		{
			var t = span.Slice( pos, 16 );
			var tDt = BinaryPrimitives.ReadSingleLittleEndian( t );
			var compression = t[4];
			var tFrames = BinaryPrimitives.ReadUInt16LittleEndian( t[6..] );
			var addr = (int)BinaryPrimitives.ReadUInt32LittleEndian( t[8..] );
			var addrFallback = (int)BinaryPrimitives.ReadUInt32LittleEndian( t[12..] );
			trackSpecs[i] = new AnimTrack( compression, tFrames, addr, addrFallback, tDt );
			pos += 16;
		}

		var dataLen = ReadPackedInt( span, ref pos );
		if ( dataLen < 0 || pos + dataLen > data.Length )
			throw new InvalidDataException( $"Lipsync invalid dataLen={dataLen} at offset {pos} (len={data.Length})" );

		var keyDataStart = pos;
		pos += dataLen;

		var numFrames = 0;
		var dt = fps > 0 ? 1f / fps : 0f;
		if ( pos + 8 <= data.Length )
		{
			numFrames = (int)BinaryPrimitives.ReadUInt32LittleEndian( span[pos..] );
			dt = BinaryPrimitives.ReadSingleLittleEndian( span[(pos + 4)..] );
		}

		var keyData = data.AsSpan( keyDataStart, dataLen ).ToArray();
		var tracks = new List<W3LipsyncTrack>( numFloatTracks );
		var active = 0;

		for ( var i = 0; i < numFloatTracks; i++ )
		{
			var spec = trackSpecs[i];
			var decoded = W2Animation.DecodeFloats( keyData, spec, 0, duration );
			var vals = SanitizeFloats( decoded.Values );
			if ( spec.NumFrames > 1 || (vals.Length == 1 && vals[0] != 0f) )
				active++;

			tracks.Add( new W3LipsyncTrack( i, null, spec.Compression, spec.NumFrames, spec.Dt, decoded.Times, vals ) );
		}

		return new W3LipsyncData(
			duration,
			fps,
			numFrames,
			dt,
			numBones,
			numFloatTracks,
			active,
			tracks );
	}

	static float[] SanitizeFloats( float[] values )
	{
		for ( var i = 0; i < values.Length; i++ )
		{
			if ( !float.IsFinite( values[i] ) )
				values[i] = 0f;
		}

		return values;
	}

	static List<string> ReadSkeletonNames( Cr2wFile file, int chunkIndex, string arrayName )
	{
		if ( chunkIndex < 0 || chunkIndex >= file.Chunks.Count || file.Chunks[chunkIndex].TypeName != "CSkeleton" )
			return [];

		var skel = Cr2wReader.ReadChunk( file, file.Chunks[chunkIndex], out _ );
		var arr = skel.Get<Cr2wArray>( arrayName );
		if ( arr is null )
			return [];

		var names = new List<string>( arr.Items.Count );
		foreach ( var item in arr.Items )
		{
			if ( item is Cr2wStruct s )
			{
				var name = (s.Get( "name" ) as Cr2wScalar)?.Text ?? (s.Get( "nameAsCName" ) as Cr2wScalar)?.Text ?? "";
				names.Add( name );
			}
		}

		return names;
	}

	static int ReadPackedInt( ReadOnlySpan<byte> data, ref int pos )
	{
		if ( pos >= data.Length )
			throw new InvalidDataException( "truncated packed int" );

		var b = data[pos++];
		var neg = (b & 0x80) != 0;
		var value = b & 0x3F;
		var more = (b & 0x40) != 0;
		var shift = 6;

		while ( more )
		{
			if ( pos >= data.Length || shift > 27 )
				throw new InvalidDataException( "bad packed int" );

			b = data[pos++];
			value |= (b & 0x7F) << shift;
			more = (b & 0x80) != 0;
			shift += 7;
		}

		return neg ? -value : value;
	}
}
