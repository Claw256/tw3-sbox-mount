using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tw3.Archive;
using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>RGBA color (0..255 per channel) from a CR2W <c>Color</c> property.</summary>
public sealed record W2ParticleColor( byte R, byte G, byte B, byte A );

/// <summary>Scalar min/max range (or sampled curve summary) for a particle property.</summary>
public sealed record W2ParticleRange( float Min, float Max, float[]? Samples = null );

/// <summary>2D or 3D vector min/max range (or sampled curve summary) for a particle property.</summary>
public sealed record W2ParticleVecRange( float[] Min, float[] Max, int Dimensions );

/// <summary>RGB(+A) color min/max range for initial particle color.</summary>
public sealed record W2ParticleColorRange( float[] MinRgb, float[] MaxRgb, float? MinAlpha, float? MaxAlpha );

/// <summary>One decoded <c>CParticleEmitter</c> inside a <c>.w2p</c> <c>CParticleSystem</c>.</summary>
public sealed record W2ParticleEmitter(
	string Name,
	string? Material,
	string? MaterialGraph,
	IReadOnlyList<string> Textures,
	uint MaxParticles,
	W2ParticleRange? BirthRate,
	W2ParticleRange? LifeTime,
	W2ParticleVecRange? InitialVelocity,
	W2ParticleVecRange? InitialSize,
	W2ParticleColorRange? InitialColor,
	string? DrawerType,
	string? MeshPath,
	IReadOnlyList<string> MeshPaths,
	bool KeepSimulationLocal,
	int EmitterLoops,
	float WindInfluence );

/// <summary>
/// A cooked <c>.w2p</c> (<c>CParticleSystem</c>): emitter definitions, materials, textures,
/// mesh drawers, and baked initializer ranges (lifetime, size, velocity, color).
/// </summary>
public sealed class W2Particle
{
	static readonly JsonSerializerOptions JsonOptions = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		WriteIndented = false,
	};

	public IReadOnlyList<W2ParticleEmitter> Emitters { get; }
	public W2ParticleColor? PreviewBackgroundColor { get; }
	public float? AutoHideRange { get; }
	public float? AutoHideDistance { get; }
	public float? PrewarmingTime { get; }
	public string? RenderingPlane { get; }

	W2Particle(
		List<W2ParticleEmitter> emitters,
		W2ParticleColor? previewBackgroundColor,
		float? autoHideRange,
		float? autoHideDistance,
		float? prewarmingTime,
		string? renderingPlane )
	{
		Emitters = emitters;
		PreviewBackgroundColor = previewBackgroundColor;
		AutoHideRange = autoHideRange;
		AutoHideDistance = autoHideDistance;
		PrewarmingTime = prewarmingTime;
		RenderingPlane = renderingPlane;
	}

	/// <summary>Parses a cooked <c>.w2p</c> CR2W file.</summary>
	public static W2Particle Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		var psIndex = -1;
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName == "CParticleSystem" )
			{
				psIndex = i;
				break;
			}
		}

		if ( psIndex < 0 )
			throw new InvalidDataException( "Not a CParticleSystem (.w2p)" );

		var ps = Cr2wReader.ReadChunk( file, file.Chunks[psIndex], out _ );
		var previewBg = ReadColor( ps.Get<Cr2wStruct>( "previewBackgroundColor" ) );
		var autoHideRange = ReadOptionalFloat( ps, "autoHideRange" );
		var autoHideDistance = ReadOptionalFloat( ps, "autoHideDistance" );
		var prewarmingTime = ReadOptionalFloat( ps, "prewarmingTime" );
		var renderingPlane = (ps.Get( "renderingPlane" ) as Cr2wScalar)?.Text;

		var emitterIndices = new List<int>();
		if ( ps.Get<Cr2wArray>( "emitters" ) is { } emittersArr )
		{
			foreach ( var item in emittersArr.Items )
			{
				if ( item is Cr2wScalar { Integer: > 0 and var h } )
				{
					var idx = (int)h - 1;
					if ( idx >= 0 && idx < file.Chunks.Count )
						emitterIndices.Add( idx );
				}
			}
		}
		else
		{
			for ( var i = 0; i < file.Chunks.Count; i++ )
			{
				if ( file.Chunks[i].TypeName == "CParticleEmitter" )
					emitterIndices.Add( i );
			}
		}

		var emitters = new List<W2ParticleEmitter>( emitterIndices.Count );
		foreach ( var idx in emitterIndices )
		{
			var chunk = file.Chunks[idx];
			if ( chunk.TypeName != "CParticleEmitter" )
				continue;

			emitters.Add( ParseEmitter( file, chunk ) );
		}

		return new W2Particle( emitters, previewBg, autoHideRange, autoHideDistance, prewarmingTime, renderingPlane );
	}

	/// <summary>Serializes this particle system to compact camelCase JSON.</summary>
	public string ToJson() => JsonSerializer.Serialize( this, JsonOptions );

	static W2ParticleEmitter ParseEmitter( Cr2wFile file, Cr2wChunk chunk )
	{
		var st = Cr2wReader.ReadChunk( file, chunk, out var trailingStart );
		var trailingLimit = chunk.DataOffset + chunk.DataSize;

		var name = (st.Get( "editorName" ) as Cr2wScalar)?.Text ?? "";
		var maxParticles = (uint)((st.Get( "maxParticles" ) as Cr2wScalar)?.Integer ?? 0);
		var keepLocal = ((st.Get( "keepSimulationLocal" ) as Cr2wScalar)?.Integer ?? 0) != 0;
		var emitterLoops = (int)((st.Get( "emitterLoops" ) as Cr2wScalar)?.Integer ?? 0);
		var windInfluence = (float)((st.Get( "windInfluence" ) as Cr2wScalar)?.Real ?? 0);

		// Material, material graph, and texture parameters
		var matHandle = (int)((st.Get( "material" ) as Cr2wScalar)?.Integer ?? 0);
		var textures = new List<string>();
		ResolveMaterial( file, matHandle, out var materialRef, out var materialGraph, textures );

		// Birth rate from lods[0].birthRate evaluator chunk
		W2ParticleRange? birthRate = null;
		if ( st.Get<Cr2wArray>( "lods" ) is { Items.Count: > 0 } lods && lods.Items[0] is Cr2wStruct lod0 )
		{
			if ( lod0.Get( "birthRate" ) is Cr2wScalar { Integer: > 0 and var evalHandle } )
				birthRate = ReadFloatEvaluatorChunk( file, (int)evalHandle - 1 );
		}

		// Drawer type and optional mesh paths
		string? drawerType = null;
		var meshPaths = new List<string>();
		if ( st.Get( "particleDrawer" ) is Cr2wScalar { Integer: > 0 and var drawerHandle } )
		{
			var drawerIdx = (int)drawerHandle - 1;
			if ( drawerIdx >= 0 && drawerIdx < file.Chunks.Count )
			{
				var drawerChunk = file.Chunks[drawerIdx];
				drawerType = drawerChunk.TypeName;
				if ( drawerChunk.TypeName == "CParticleDrawerMesh" )
				{
					var drawerStruct = Cr2wReader.ReadChunk( file, drawerChunk, out _ );
					if ( drawerStruct.Get<Cr2wArray>( "meshes" ) is { } meshesArr )
					{
						foreach ( var item in meshesArr.Items )
						{
							if ( item is Cr2wScalar { Integer: < 0 and var meshHandle } )
							{
								var impPath = ResolveImportPath( file, (int)meshHandle );
								if ( impPath is not null )
									meshPaths.Add( impPath );
							}
						}
					}
				}
			}
		}

		// Baked trailing evaluator slots (verified across all 8,800 emitters in 3,797 .w2p files):
		// 0: alpha(1D), 1: color(3D), 2: lifeTime(1D), 3: position(3D) + f32 offset,
		// 4: rot(1D), 5: rot3D(3D), 6: rotRate(1D), 7: rotRate3D(3D),
		// 8: size2D(2D), 9: size3D(3D) + u8 keepAspectRatio, 10: velocity(3D).
		W2ParticleRange? lifeTime = null;
		W2ParticleVecRange? initialSize = null;
		W2ParticleVecRange? initialVelocity = null;
		W2ParticleColorRange? initialColor = null;

		if ( trailingStart < trailingLimit )
		{
			var pos = trailingStart;
			var data = file.Data;

			if ( TryReadEval( data, ref pos, trailingLimit, 1, out var alphaSamples ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out var colorSamples ) &&
				TryReadEval( data, ref pos, trailingLimit, 1, out var lifeSamples ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out _ ) &&
				TrySkip( ref pos, trailingLimit, 4 ) &&
				TryReadEval( data, ref pos, trailingLimit, 1, out _ ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out _ ) &&
				TryReadEval( data, ref pos, trailingLimit, 1, out _ ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out _ ) &&
				TryReadEval( data, ref pos, trailingLimit, 2, out var size2DSamples ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out var size3DSamples ) &&
				TrySkip( ref pos, trailingLimit, 1 ) &&
				TryReadEval( data, ref pos, trailingLimit, 3, out var velSamples ) )
			{
				if ( lifeSamples is not null )
					lifeTime = ToScalarRange( lifeSamples );

				if ( size3DSamples is not null )
					initialSize = ToVecRange( size3DSamples, 3 );
				else if ( size2DSamples is not null )
					initialSize = ToVecRange( size2DSamples, 2 );

				if ( velSamples is not null )
					initialVelocity = ToVecRange( velSamples, 3 );

				if ( colorSamples is not null || alphaSamples is not null )
				{
					var rgb = colorSamples is not null ? ToVecRange( colorSamples, 3 ) : null;
					var alpha = alphaSamples is not null ? ToScalarRange( alphaSamples ) : null;
					initialColor = new W2ParticleColorRange(
						rgb?.Min ?? [1f, 1f, 1f],
						rgb?.Max ?? [1f, 1f, 1f],
						alpha?.Min,
						alpha?.Max );
				}
			}
		}

		return new W2ParticleEmitter(
			name,
			materialRef,
			materialGraph,
			textures,
			maxParticles,
			birthRate,
			lifeTime,
			initialVelocity,
			initialSize,
			initialColor,
			drawerType,
			meshPaths.Count > 0 ? meshPaths[0] : null,
			meshPaths,
			keepLocal,
			emitterLoops,
			windInfluence );
	}

	static void ResolveMaterial( Cr2wFile file, int handle, out string? materialRef, out string? materialGraph, List<string> textures )
	{
		materialRef = null;
		materialGraph = null;
		if ( handle == 0 )
			return;

		if ( handle < 0 )
		{
			var impPath = ResolveImportPath( file, handle );
			materialRef = impPath;
			if ( impPath is not null && impPath.EndsWith( ".w2mg", StringComparison.OrdinalIgnoreCase ) )
				materialGraph = impPath;
			return;
		}

		var chunkIdx = handle - 1;
		if ( chunkIdx < 0 || chunkIdx >= file.Chunks.Count )
			return;

		var matChunk = file.Chunks[chunkIdx];
		materialRef = $"{matChunk.TypeName}#{handle}";
		if ( matChunk.TypeName != "CMaterialInstance" )
			return;

		var matStruct = Cr2wReader.ReadChunk( file, matChunk, out var paramStart );
		var baseHandle = (int)((matStruct.Get( "baseMaterial" ) as Cr2wScalar)?.Integer ?? 0);
		if ( baseHandle < 0 )
			materialGraph = ResolveImportPath( file, baseHandle );

		// Trailing CMaterialInstance parameter block: u32 count, then count * (u32 size, u16 nameId, u16 typeId, value)
		var limit = matChunk.DataOffset + matChunk.DataSize;
		if ( paramStart + 4 > limit )
			return;

		var data = file.Data;
		var paramCount = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( paramStart ) );
		var pos = paramStart + 4;
		var seenTex = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

		for ( var i = 0; i < paramCount && pos + 8 <= limit; i++ )
		{
			var pSize = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( pos ) );
			if ( pSize < 8 || pos + pSize > limit )
				break;

			var typeId = BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( pos + 6 ) );
			if ( typeId < file.Names.Count )
			{
				var typeName = file.Names[typeId];
				if ( typeName.StartsWith( "handle:", StringComparison.Ordinal ) && pSize >= 12 )
				{
					var valHandle = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( pos + 8 ) );
					if ( valHandle < 0 )
					{
						var imp = ResolveImportPath( file, valHandle );
						if ( imp is not null && seenTex.Add( imp ) )
							textures.Add( imp );
					}
				}
			}

			pos += pSize;
		}
	}

	static W2ParticleRange? ReadFloatEvaluatorChunk( Cr2wFile file, int chunkIdx )
	{
		if ( chunkIdx < 0 || chunkIdx >= file.Chunks.Count )
			return null;

		var chunk = file.Chunks[chunkIdx];
		var st = Cr2wReader.ReadChunk( file, chunk, out _ );

		return chunk.TypeName switch
		{
			"CEvaluatorFloatConst" => ReadSingleRange( st, "value" ),
			"CEvaluatorFloatStartEnd" => ReadMinMaxRange( st, "start", "end" ),
			"CEvaluatorFloatRandomUniform" => ReadMinMaxRange( st, "min", "max" ),
			_ => null,
		};
	}

	static W2ParticleRange? ReadSingleRange( Cr2wStruct st, string field )
	{
		if ( st.Get( field ) is not Cr2wScalar s )
			return null;
		var v = (float)s.Real;
		return new W2ParticleRange( v, v );
	}

	static W2ParticleRange? ReadMinMaxRange( Cr2wStruct st, string minField, string maxField )
	{
		var a = st.Get( minField ) as Cr2wScalar;
		var b = st.Get( maxField ) as Cr2wScalar;
		if ( a is null && b is null )
			return null;
		var v0 = (float)(a?.Real ?? 0);
		var v1 = (float)(b?.Real ?? 0);
		return new W2ParticleRange( v0, v1 );
	}

	static bool TrySkip( ref int pos, int limit, int count )
	{
		if ( pos + count > limit )
			return false;
		pos += count;
		return true;
	}

	static bool TryReadEval( byte[] data, ref int pos, int limit, int dim, out float[]? samples )
	{
		samples = null;
		if ( pos >= limit )
			return false;

		var tag = data[pos++];
		if ( tag == 0x80 )
			return true;

		var count = tag & 0x7F;
		var byteLen = count * dim * 4;
		if ( pos + byteLen > limit )
			return false;

		var floats = new float[count * dim];
		for ( var i = 0; i < floats.Length; i++ )
			floats[i] = BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( pos + i * 4 ) );

		pos += byteLen;
		samples = floats;
		return true;
	}

	static W2ParticleRange ToScalarRange( float[] samples )
	{
		if ( samples.Length == 0 )
			return new W2ParticleRange( 0, 0 );
		if ( samples.Length == 1 )
			return new W2ParticleRange( samples[0], samples[0] );
		if ( samples.Length == 2 )
			return new W2ParticleRange( samples[0], samples[1] );

		var min = samples[0];
		var max = samples[0];
		for ( var i = 1; i < samples.Length; i++ )
		{
			if ( samples[i] < min ) min = samples[i];
			if ( samples[i] > max ) max = samples[i];
		}

		return new W2ParticleRange( min, max, samples );
	}

	static W2ParticleVecRange ToVecRange( float[] samples, int dim )
	{
		var count = samples.Length / dim;
		var min = new float[dim];
		var max = new float[dim];
		if ( count == 0 )
			return new W2ParticleVecRange( min, max, dim );

		for ( var d = 0; d < dim; d++ )
			min[d] = max[d] = samples[d];

		for ( var i = 1; i < count; i++ )
		{
			for ( var d = 0; d < dim; d++ )
			{
				var v = samples[i * dim + d];
				if ( v < min[d] ) min[d] = v;
				if ( v > max[d] ) max[d] = v;
			}
		}

		return new W2ParticleVecRange( min, max, dim );
	}

	static W2ParticleColor? ReadColor( Cr2wStruct? c )
	{
		if ( c is null )
			return null;
		var r = (byte)((c.Get( "Red" ) as Cr2wScalar)?.Integer ?? 0);
		var g = (byte)((c.Get( "Green" ) as Cr2wScalar)?.Integer ?? 0);
		var b = (byte)((c.Get( "Blue" ) as Cr2wScalar)?.Integer ?? 0);
		var a = (byte)((c.Get( "Alpha" ) as Cr2wScalar)?.Integer ?? 255);
		return new W2ParticleColor( r, g, b, a );
	}

	static float? ReadOptionalFloat( Cr2wStruct st, string name )
		=> st.Get( name ) is Cr2wScalar s ? (float)s.Real : null;

	static string? ResolveImportPath( Cr2wFile file, int handle )
	{
		if ( handle >= 0 )
			return null;
		var idx = -handle - 1;
		if ( idx < 0 || idx >= file.Imports.Count )
			return null;
		return BundleIndex.NormalizePath( file.Imports[idx].Path );
	}
}
