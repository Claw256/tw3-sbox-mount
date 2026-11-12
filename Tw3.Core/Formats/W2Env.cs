using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>What kind of value an environment parameter holds.</summary>
public enum EnvParamKind
{
	/// <summary>Bool property.</summary>
	Bool,
	/// <summary>Float or integer property.</summary>
	Number,
	/// <summary>String or enum property (the text as stored).</summary>
	Text,
	/// <summary>Resource handle (the import path).</summary>
	Handle,
	/// <summary>Chunk handle (points at a chunk of the same file, e.g. a C2dArray).</summary>
	ChunkHandle,
	/// <summary>SSimpleCurve.</summary>
	Curve,
}

/// <summary>One point of an <see cref="EnvParamKind.Curve"/> parameter (SCurveDataEntry).</summary>
/// <param name="Time">Time of the point (0..1 over the game day for day-cycle curves; assumed).</param>
/// <param name="ControlPoint">The Vector control point, or null when the entry has none.</param>
/// <param name="Value">The scalar value, or NaN when the entry has none (colour curves carry the colour in ControlPoint).</param>
/// <param name="CurveTypeLeft">Interpolation from the previous point (1 in most entries seen).</param>
/// <param name="CurveTypeRight">Interpolation to the next point.</param>
public sealed record EnvCurvePoint( float Time, (float X, float Y, float Z, float W)? ControlPoint, float Value, int CurveTypeLeft, int CurveTypeRight );

/// <summary>One flattened parameter of an environment definition. <see cref="Name"/> is "group.param" from the root struct.</summary>
public sealed record EnvParam( string Name, string TypeName, EnvParamKind Kind, double Number, string? Text, List<EnvCurvePoint>? Curve );

/// <summary>
/// An environment/sky definition (.env, CEnvironmentDefinition). The file is a CR2W property tree:
/// chunk 0 CEnvironmentDefinition with one <c>envParams</c> (CAreaEnvironmentParams) struct of named
/// parameter groups (m_finalColorBalance, m_ssaoNV, ...), each mixing scalars, bools, resource handles
/// and SSimpleCurve day-cycle curves. <see cref="Parse"/> flattens the tree; no interpretation of what
/// the parameters do is attempted here. Verified by sweep over all 752 .env (Tw3.Tool env env-sweep):
/// every file parses, every curve is an SSimpleCurve with 2-5 fields per point (time plus a Vector
/// control point, and for scalar curves a scalar value and two u16 curve types).
/// The property name table of these files truncates the SCurveDataEntry field names ("me", "ntrolPoint",
/// "lue", "rveTypeL", "rveTypeR"), so the fields are matched by suffix.
/// </summary>
public sealed class W2Environment
{
	public List<EnvParam> Params { get; } = [];

	/// <summary>All parameters whose name starts with the given group prefix (e.g. "m_sky").</summary>
	public IEnumerable<EnvParam> Where( string prefix ) => Params.Where( p => p.Name.StartsWith( prefix, StringComparison.Ordinal ) );

	public static W2Environment Parse( byte[] data )
	{
		var file = Cr2wFile.Parse( data );
		if ( file.Chunks.Count < 1 || file.Chunks[0].TypeName != "CEnvironmentDefinition" )
			throw new InvalidDataException( "not a CEnvironmentDefinition" );

		var s = Cr2wReader.ReadChunk( file, file.Chunks[0], out _ );
		var env = new W2Environment();
		var root = s.Get<Cr2wStruct>( "envParams" ) ?? throw new InvalidDataException( "no envParams" );
		Walk( file, root, "envParams", env.Params );
		return env;
	}

	static void Walk( Cr2wFile file, Cr2wStruct s, string prefix, List<EnvParam> into )
	{
		foreach ( var f in s.Fields )
		{
			var name = prefix + "." + f.Name;
			switch ( f.Value )
			{
				case Cr2wScalar v when f.TypeName.StartsWith( "handle:", StringComparison.Ordinal ):
					if ( v.Integer < 0 && -v.Integer <= file.Imports.Count )
						into.Add( new EnvParam( name, f.TypeName, EnvParamKind.Handle, v.Integer, file.Imports[(int)(-v.Integer - 1)].Path, null ) );
					else
						into.Add( new EnvParam( name, f.TypeName, EnvParamKind.ChunkHandle, v.Integer, v.Integer > 0 ? $"chunk {v.Integer - 1}" : null, null ) );
					break;
				case Cr2wScalar v when f.TypeName == "Bool":
					into.Add( new EnvParam( name, f.TypeName, EnvParamKind.Bool, v.Integer, null, null ) );
					break;
				case Cr2wScalar v when f.TypeName is "Float" or "Double" or "Int8" or "Uint8" or "Int16" or "Uint16" or "Int32" or "Uint32" or "Int64" or "Uint64":
					into.Add( new EnvParam( name, f.TypeName, EnvParamKind.Number, f.TypeName is "Float" or "Double" ? v.Real : v.Integer, null, null ) );
					break;
				case Cr2wScalar v:
					into.Add( new EnvParam( name, f.TypeName, EnvParamKind.Text, 0, v.Text, null ) );
					break;
				case Cr2wStruct sub when f.TypeName.StartsWith( "SSimpleCurve", StringComparison.Ordinal ) || sub.Get( "dataCurveValues" ) is Cr2wArray:
					into.Add( new EnvParam( name, f.TypeName, EnvParamKind.Curve, 0, sub.Get<Cr2wScalar>( "CurveType" )?.Text, ReadCurve( sub ) ) );
					break;
				case Cr2wStruct sub:
					Walk( file, sub, name, into );
					break;
				case Cr2wArray a:
					for ( var i = 0; i < a.Items.Count; i++ )
						if ( a.Items[i] is Cr2wStruct sub )
							Walk( file, sub, $"{name}[{i}]", into );
					break;
			}
		}
	}

	static List<EnvCurvePoint> ReadCurve( Cr2wStruct curve )
	{
		var points = new List<EnvCurvePoint>();
		foreach ( var item in curve.Get<Cr2wArray>( "dataCurveValues" )?.Items.OfType<Cr2wStruct>() ?? [] )
		{
			float time = 0, value = float.NaN, left = 0, right = 0;
			(float, float, float, float)? control = null;
			foreach ( var f in item.Fields )
			{
				switch ( f.Value )
				{
					case Cr2wScalar v when f.Name.EndsWith( "me", StringComparison.Ordinal ) && f.TypeName == "Float":
						time = (float)v.Real;
						break;
					case Cr2wScalar v when f.Name.EndsWith( "lue", StringComparison.Ordinal ) && f.TypeName == "Float":
						value = (float)v.Real;
						break;
					case Cr2wScalar v when f.Name.EndsWith( "rveTypeL", StringComparison.Ordinal ):
						left = v.Integer;
						break;
					case Cr2wScalar v when f.Name.EndsWith( "rveTypeR", StringComparison.Ordinal ):
						right = v.Integer;
						break;
					case Cr2wStruct v when f.TypeName == "Vector":
						control = ((float)(v.Get<Cr2wScalar>( "X" )?.Real ?? 0), (float)(v.Get<Cr2wScalar>( "Y" )?.Real ?? 0),
							(float)(v.Get<Cr2wScalar>( "Z" )?.Real ?? 0), (float)(v.Get<Cr2wScalar>( "W" )?.Real ?? 0));
						break;
				}
			}

			points.Add( new EnvCurvePoint( time, control, value, (int)left, (int)right ) );
		}

		return points;
	}
}
