using Tw3.Archive;
using Tw3.Formats;

/// <summary>Offline sweeps for environment/sky definitions (.env, CEnvironmentDefinition).</summary>
static class EnvProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static void Bump( Dictionary<string, int> d, string key, int n = 1 ) => d[key] = d.GetValueOrDefault( key ) + n;

	/// <summary>Dispatches the env-* commands.</summary>
	public static int Run( string[] args )
	{
		switch ( args[0] )
		{
			case "env-sweep": return Sweep();
			case "env-dump": return Dump( args[1] );
			default: Console.Error.WriteLine( $"unknown env command {args[0]}" ); return 2;
		}
	}

	// Tw3.Tool env-sweep - parse every .env with W2Environment.Parse: parameter groups and kinds,
	// curve counts and point counts, curve types, handle targets present in the bundles. Numbers quoted in docs\S4_WORLD.md.
	public static int Sweep()
	{
		using var index = BundleIndex.Open( Bundles );
		int files = 0, bad = 0, paramsTotal = 0, curves = 0, curvePoints = 0, handles = 0, handlesPresent = 0, chunkHandles = 0, pointsWithoutValue = 0, pointsWithoutControl = 0;
		int nonMonotonicCurves = 0, curvePointsFirst = int.MaxValue, curvePointsLast = 0;
		var kinds = new Dictionary<string, int>();
		var groups = new Dictionary<string, int>();
		var textTypes = new Dictionary<string, int>();
		var curveTypes = new Dictionary<string, int>();
		var handleClasses = new Dictionary<string, int>();
		var failures = new Dictionary<string, int>();

		foreach ( (string path, BundleEntry entry) in index.Files.Where( f => f.Key.EndsWith( ".env", StringComparison.OrdinalIgnoreCase ) ) )
		{
			files++;
			W2Environment env;
			try { env = W2Environment.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { bad++; Bump( failures, ex.Message[..Math.Min( 70, ex.Message.Length )] ); if ( bad <= 5 ) Console.WriteLine( $"  FAIL {path}: {ex.Message}" ); continue; }

			paramsTotal += env.Params.Count;
			foreach ( var p in env.Params )
			{
				Bump( kinds, p.Kind.ToString() );
				var rest = p.Name.StartsWith( "envParams.", StringComparison.Ordinal ) ? p.Name[10..] : p.Name;
				var dot = rest.IndexOf( '.' );
				Bump( groups, dot > 0 ? rest[..dot] : rest );
				switch ( p.Kind )
				{
					case EnvParamKind.Handle:
						handles++;
						Bump( handleClasses, p.TypeName );
						if ( p.Text is not null && index.TryGet( p.Text, out _ ) ) handlesPresent++;
						break;
					case EnvParamKind.ChunkHandle:
						chunkHandles++;
						break;
					case EnvParamKind.Text:
						Bump( textTypes, p.TypeName );
						break;
					case EnvParamKind.Curve:
						curves++;
						Bump( curveTypes, p.Text ?? "(no type)" );
						if ( p.Curve is { } points )
						{
							curvePoints += points.Count;
							curvePointsFirst = Math.Min( curvePointsFirst, points.Count );
							curvePointsLast = Math.Max( curvePointsLast, points.Count );
							pointsWithoutValue += points.Count( q => float.IsNaN( q.Value ) );
							pointsWithoutControl += points.Count( q => q.ControlPoint is null );
							for ( var i = 1; i < points.Count; i++ )
								if ( points[i].Time < points[i - 1].Time ) { nonMonotonicCurves++; break; }
						}

						break;
				}
			}
		}

		Console.WriteLine( $".env {files} files: parsed {files - bad}, failed {bad}, {paramsTotal} parameters" );
		foreach ( var (k, n) in failures.OrderByDescending( x => x.Value ).Take( 5 ) ) Console.WriteLine( $"  fail {n}  {k}" );
		Console.WriteLine( "kinds:" );
		foreach ( var (k, n) in kinds.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( $"curves {curves} with {curvePoints} points ({curvePointsFirst}..{curvePointsLast} per curve); points without a scalar value {pointsWithoutValue} (colour curves), without a control point {pointsWithoutControl}; curves with non-monotonic time {nonMonotonicCurves}" );
		Console.WriteLine( "curve types:" );
		foreach ( var (k, n) in curveTypes.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( $"handles {handles} (targets present in bundles {handlesPresent}), chunk handles {chunkHandles}" );
		foreach ( var (k, n) in handleClasses.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "parameter groups (top level under envParams):" );
		foreach ( var (k, n) in groups.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {n,8}  {k}" );
		Console.WriteLine( "text/enum parameter types:" );
		foreach ( var (k, n) in textTypes.OrderByDescending( x => x.Value ).Take( 20 ) ) Console.WriteLine( $"  {n,8}  {k}" );
		return 0;
	}

	// Tw3.Tool env-dump <path> - the flattened parameter list of one .env (curves shown as first/last point).
	public static int Dump( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var env = W2Environment.Parse( index.Read( path ) );
		Console.WriteLine( $"{path}: {env.Params.Count} parameters" );
		foreach ( var p in env.Params )
		{
			switch ( p.Kind )
			{
				case EnvParamKind.Curve:
					var pts = p.Curve ?? [];
					var first = pts.Count > 0 ? pts[0] : null;
					var last = pts.Count > 0 ? pts[^1] : null;
					Console.WriteLine( $"  {p.Name,-55} curve {p.Text,-10} {pts.Count,3} points  t {first?.Time:F2}..{last?.Time:F2}  value {(first is null ? "" : float.IsNaN( first.Value ) ? $"({first.ControlPoint?.X:F1}, {first.ControlPoint?.Y:F1}, {first.ControlPoint?.Z:F1}, {first.ControlPoint?.W:F1})" : $"{first.Value:F3}")} .. {(last is null ? "" : float.IsNaN( last.Value ) ? $"({last.ControlPoint?.X:F1}, {last.ControlPoint?.Y:F1}, {last.ControlPoint?.Z:F1}, {last.ControlPoint?.W:F1})" : $"{last.Value:F3}")}" );
					break;
				case EnvParamKind.Number:
					Console.WriteLine( $"  {p.Name,-55} {p.TypeName,-12} {p.Number}" );
					break;
				default:
					Console.WriteLine( $"  {p.Name,-55} {p.Kind,-12} {p.Text}" );
					break;
			}
		}

		return 0;
	}
}
