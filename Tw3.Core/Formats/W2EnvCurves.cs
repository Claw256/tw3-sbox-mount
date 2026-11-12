using Tw3.CR2W;

namespace Tw3.Formats;

/// <summary>
/// A day-cycle curve (SSimpleCurve) as plain arrays. Times are the fraction of the game day (0..1, **assumed**; hour = time * 24). Scalar curves carry one value per point,
/// colour curves four (R, G, B in 0..255 as stored, and W, the scale of SCT_ColorScaled or 1 for SCT_Color). A curve with one point is a constant. Interpolation here is linear and
/// cyclic (the day wraps from the last point to the first); the game's own curveType codes (all 1 in the world trajectory) are not decoded.
/// </summary>
public sealed class DayCurve
{
	public float[] Times { get; init; } = [];
	/// <summary>One row per point, 1 component for scalar curves, 4 for colour / vector curves.</summary>
	public float[][] Values { get; init; } = [];
	public bool IsColor { get; init; }
	public string? CurveType { get; init; }
	public int Count => Times.Length;

	/// <summary>Evaluates all components at day fraction <paramref name="t"/> (wrapped into 0..1). Empty curve: an empty array.</summary>
	public float[] Eval( double t )
	{
		var n = Times.Length;
		if ( n == 0 ) return [];
		if ( n == 1 ) return (float[])Values[0].Clone();
		t -= Math.Floor( t );
		// find the last point with time <= t
		var i = -1;
		for ( var k = 0; k < n; k++ ) if ( Times[k] <= t ) i = k;
		int a, b;
		double ta, tb;
		if ( i < 0 ) { a = n - 1; b = 0; ta = Times[a] - 1; tb = Times[b]; }
		else if ( i == n - 1 ) { a = n - 1; b = 0; ta = Times[a]; tb = Times[b] + 1; }
		else { a = i; b = i + 1; ta = Times[a]; tb = Times[b]; }
		var f = tb > ta ? (float)((t - ta) / (tb - ta)) : 0f;
		var va = Values[a];
		var vb = Values[b];
		var r = new float[va.Length];
		for ( var c = 0; c < r.Length; c++ ) r[c] = va[c] + (vb[c] - va[c]) * f;
		return r;
	}

	/// <summary>Scalar evaluation (the first component).</summary>
	public float Scalar( double t ) => Eval( t ) is { Length: > 0 } v ? v[0] : float.NaN;

	/// <summary>Builds a curve from a flattened <see cref="W2Environment"/> curve parameter (colour curves SCT_Color / SCT_ColorScaled keep their four components, all others one scalar).</summary>
	public static DayCurve FromParam( EnvParam p )
	{
		var color = p.Text is "SCT_Color" or "SCT_ColorScaled";
		var pts = (p.Curve ?? []).OrderBy( q => q.Time ).ToList();
		return new DayCurve
		{
			Times = [.. pts.Select( q => q.Time )],
			Values = [.. pts.Select( q => color ? (q.ControlPoint is { } c ? new[] { c.X, c.Y, c.Z, c.W } : [0f, 0f, 0f, 0f]) : new[] { float.IsNaN( q.Value ) ? 0f : q.Value } )],
			IsColor = color,
			CurveType = p.Text,
		};
	}

	/// <summary>Builds a curve from a parsed SSimpleCurve struct (field names of the point entries are truncated in the files: matched by suffix).</summary>
	public static DayCurve FromStruct( Cr2wStruct curve )
	{
		var type = curve.Get<Cr2wScalar>( "CurveType" )?.Text;
		var times = new List<float>();
		var rows = new List<float[]>();
		var color = type is "SCT_Color" or "SCT_ColorScaled" or "SCT_Vector";
		foreach ( var item in curve.Get<Cr2wArray>( "dataCurveValues" )?.Items.OfType<Cr2wStruct>() ?? [] )
		{
			float time = 0, value = float.NaN;
			float[]? control = null;
			foreach ( var f in item.Fields )
			{
				switch ( f.Value )
				{
					case Cr2wScalar v when f.Name.EndsWith( "me", StringComparison.Ordinal ) && f.TypeName == "Float": time = (float)v.Real; break;
					case Cr2wScalar v when f.Name.EndsWith( "lue", StringComparison.Ordinal ) && f.TypeName == "Float": value = (float)v.Real; break;
					case Cr2wStruct v when f.TypeName == "Vector":
						control = [(float)(v.Get<Cr2wScalar>( "X" )?.Real ?? 0), (float)(v.Get<Cr2wScalar>( "Y" )?.Real ?? 0), (float)(v.Get<Cr2wScalar>( "Z" )?.Real ?? 0), (float)(v.Get<Cr2wScalar>( "W" )?.Real ?? 0)];
						break;
				}
			}

			times.Add( time );
			rows.Add( color && control is not null ? control : [float.IsNaN( value ) ? 0 : value] );
		}

		return new DayCurve { Times = [.. times], Values = [.. rows], IsColor = color, CurveType = type };
	}
}

/// <summary>
/// The sun and moon path of a world: <c>SWorldEnvironmentParameters.globalLightingTrajectory</c> (CGlobalLightingTrajectory) of the .w2w CGameWorld chunk. Verified by dumping
/// prolog_village.w2w: fields yawDegrees, sunCurveShiftFactor, five SSimpleCurve (sunHeight, moonHeight, lightHeight, lightDirChoice, skyDayAmount), moonShaftsBeginHour / EndHour.
/// </summary>
public sealed class W2WorldTrajectory
{
	public float YawDegrees { get; init; }
	public float SunCurveShiftFactor { get; init; }
	public float MoonShaftsBeginHour { get; init; }
	public float MoonShaftsEndHour { get; init; }
	public Dictionary<string, DayCurve> Curves { get; } = [];

	public static W2WorldTrajectory Parse( byte[] w2w )
	{
		var file = Cr2wFile.Parse( w2w );
		var idx = -1;
		for ( var i = 0; i < file.Chunks.Count && idx < 0; i++ )
			if ( file.Chunks[i].TypeName == "CGameWorld" ) idx = i;
		if ( idx < 0 ) throw new InvalidDataException( "no CGameWorld chunk" );
		var gw = Cr2wReader.ReadChunk( file, file.Chunks[idx], out _ );
		var t = gw.Get<Cr2wStruct>( "environmentParameters" )?.Get<Cr2wStruct>( "globalLightingTrajectory" ) ?? throw new InvalidDataException( "no globalLightingTrajectory" );
		float Fl( string n ) => t.Get<Cr2wScalar>( n ) is { } x ? (float)x.Real : 0;
		var r = new W2WorldTrajectory { YawDegrees = Fl( "yawDegrees" ), SunCurveShiftFactor = Fl( "sunCurveShiftFactor" ), MoonShaftsBeginHour = Fl( "moonShaftsBeginHour" ), MoonShaftsEndHour = Fl( "moonShaftsEndHour" ) };
		foreach ( var f in t.Fields )
			if ( f.Value is Cr2wStruct s && s.Get( "dataCurveValues" ) is Cr2wArray )
				r.Curves[f.Name] = DayCurve.FromStruct( s );
		return r;
	}
}
