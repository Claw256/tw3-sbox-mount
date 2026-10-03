using System.Numerics;
using Tw3.Archive;
using Tw3.CR2W;
using Tw3.Formats;

/// <summary>Investigation aid for .w2anims: the animation list of a set, and one animation's track table and raw data.</summary>
static class AnimProbe
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static long Num( Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Integer ?? 0;
	static double Real( Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Real ?? 0;
	static string Text( Cr2wStruct s, string name ) => (s.Get( name ) as Cr2wScalar)?.Text ?? (s.Get( name ) as Cr2wScalar)?.Integer.ToString() ?? "-";

	// Tw3.Tool anim-sweep [max sets]: parse every .w2anims and tally buffer versions, orientation methods, compression values and frame counts per track kind
	public static int Sweep( int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var tallies = new Dictionary<string, Dictionary<string, int>>();
		void Count( string group, string key ) { if ( !tallies.TryGetValue( group, out var d ) ) tallies[group] = d = new Dictionary<string, int>(); d[key] = d.GetValueOrDefault( key ) + 1; }

		int sets = 0, animations = 0, failures = 0;
		var typeNames = new Dictionary<string, int>();
		var examples = new Dictionary<string, string>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && sets >= max ) break;
			sets++;
			try
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				foreach ( var c in file.Chunks.Where( c => c.TypeName.Contains( "AnimationBuffer" ) || c.TypeName.Contains( "Animation" ) && !c.TypeName.StartsWith( "CSkeletalAnimation" ) ) )
					typeNames[c.TypeName] = typeNames.GetValueOrDefault( c.TypeName ) + 1;

				for ( var i = 0; i < file.Chunks.Count; i++ )
				{
					if ( file.Chunks[i].TypeName != "CAnimationBufferBitwiseCompressed" ) continue;
					animations++;
					var b = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
					Count( "version", Num( b, "version" ).ToString() );
					Count( "orientation method", Text( b, "orientationCompressionMethod" ) );
					Count( "storage", Num( b, "deferredData" ) > 0 ? "deferred buffer" : (b.Get<Cr2wArray>( "data" )?.Items.Count ?? 0) > 0 ? "inline" : "none" );
					Count( "nonStreamableBones", Num( b, "nonStreamableBones" ) == (b.Get<Cr2wArray>( "bones" )?.Items.Count ?? 0) ? "all bones" : "some bones" );
					foreach ( var track in new[] { "position", "orientation", "scale" } )
						foreach ( var bone in b.Get<Cr2wArray>( "bones" )?.Items.Cast<Cr2wStruct>() ?? Enumerable.Empty<Cr2wStruct>() )
						{
							var t = bone.Get<Cr2wStruct>( track );
							if ( t is null ) continue;
							var frames = Num( t, "numFrames" );
							Count( $"{track} compression", Num( t, "compression" ).ToString() );
							Count( $"{track} frames", frames == 0 ? "0" : frames == 1 ? "1" : frames <= 8 ? "2-8" : "9+" );
							var key = $"{track} compression {Num( t, "compression" )}";
							examples.TryAdd( key, $"{path} chunk {i}" );
						}
				}
			}
			catch ( Exception ex ) { if ( failures++ < 5 ) Console.WriteLine( $"FAIL {path}: {ex.Message}" ); }
		}

		Console.WriteLine( $"{sets} sets, {animations} animation buffers, {failures} failures; animation-related chunk types: {string.Join( ", ", typeNames.Select( x => $"{x.Key}={x.Value}" ) )}" );
		foreach ( var (group, d) in tallies ) Console.WriteLine( $"  {group}: {string.Join( ", ", d.OrderByDescending( x => x.Value ).Take( 12 ).Select( x => $"{x.Key}={x.Value}" ) )}" );
		foreach ( var (k, v) in examples.OrderBy( x => x.Key ) ) Console.WriteLine( $"  e.g. {k}: {v}" );
		return failures == 0 ? 0 : 1;
	}

	// Tw3.Tool anim-probe <path.w2anims> [animation index] [bones to show]
	public static int Run( string path, int which, int bonesShown )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( path ) );
		Console.WriteLine( $"{path}: {file.Chunks.Count} chunks, {file.Buffers.Count} deferred buffers" );

		var animations = new List<(int chunk, string name, double fps, double duration, int bufferChunk)>();
		for ( var i = 0; i < file.Chunks.Count; i++ )
		{
			if ( file.Chunks[i].TypeName != "CSkeletalAnimation" ) continue;
			var a = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
			animations.Add( (i, Text( a, "name" ), Real( a, "framesPerSecond" ), Real( a, "duration" ), (int)Num( a, "animBuffer" ) - 1) );
		}

		Console.WriteLine( $"{animations.Count} animations" );
		for ( var k = 0; k < animations.Count && k < 12; k++ )
			Console.WriteLine( $"  [{k}] {animations[k].name} fps {animations[k].fps:F2} duration {animations[k].duration:F3}s, buffer chunk {animations[k].bufferChunk} ({file.Chunks[animations[k].bufferChunk].TypeName})" );

		if ( which < 0 || which >= animations.Count ) return 0;

		var anim = animations[which];
		var chunk = file.Chunks[anim.bufferChunk];
		var buffer = Cr2wReader.ReadChunk( file, chunk, out _ );
		var bones = buffer.Get<Cr2wArray>( "bones" )!.Items.Cast<Cr2wStruct>().ToList();
		var inline = buffer.Get<Cr2wArray>( "data" )?.Items.Select( x => (byte)((Cr2wScalar)x).Integer ).ToArray() ?? Array.Empty<byte>();
		var deferred = (int)Num( buffer, "deferredData" );
		byte[]? external = null;
		if ( deferred > 0 && deferred <= file.Buffers.Count )
			external = index.Read( $"{path}.{file.Buffers[deferred - 1].Index}.buffer" );

		Console.WriteLine( $"animation '{anim.name}': version {Num( buffer, "version" )}, {bones.Count} bone tracks, numFrames {Num( buffer, "numFrames" )}, dt {Real( buffer, "dt" ):F5}, duration {Real( buffer, "duration" ):F3}, nonStreamableBones {Num( buffer, "nonStreamableBones" )}, orientation method {Text( buffer, "orientationCompressionMethod" )}" );
		Console.WriteLine( $"  inline data {inline.Length} bytes, deferredData {deferred}{(external is null ? "" : $" -> {external.Length} bytes")}" );

		foreach ( var (b, i) in bones.Select( ( b, i ) => (b, i) ).Take( bonesShown ) )
		{
			string Describe( string track )
			{
				var t = b.Get<Cr2wStruct>( track )!;
				return $"{track[..3]}: comp {Num( t, "compression" )} frames {Num( t, "numFrames" )} addr {Num( t, "dataAddr" )}/{Num( t, "dataAddrFallback" )} dt {Real( t, "dt" ):F4}";
			}

			Console.WriteLine( $"  bone {i}: {Describe( "position" )} | {Describe( "orientation" )} | {Describe( "scale" )}" );
		}

		var data = external ?? inline;
		Console.WriteLine( $"  first data bytes: {Convert.ToHexString( data.AsSpan( 0, Math.Min( 96, data.Length ) ) )}" );

		// Compression and frame count tallies over all tracks of this animation
		foreach ( var track in new[] { "position", "orientation", "scale" } )
		{
			var tally = bones.GroupBy( b => { var t = b.Get<Cr2wStruct>( track )!; return $"comp {Num( t, "compression" )} frames {Num( t, "numFrames" )}"; } ).OrderByDescending( g => g.Count() ).Take( 8 );
			Console.WriteLine( $"  {track}: {string.Join( "; ", tally.Select( g => $"{g.Key} x{g.Count()}" ) )}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-verify: decodes every animation of every set and checks the result against what must hold for a correct decode.</summary>
static class AnimVerify
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	sealed class Tally
	{
		public long Total, Matched, Baseline;
	}

	static double Angle( Quaternion a, Quaternion b ) => 2 * Math.Acos( Math.Min( 1, Math.Abs( Quaternion.Dot( a, b ) ) ) );

	// Tw3.Tool anim-verify [max sets]
	public static int Run( int max )
	{
		using var index = BundleIndex.Open( Bundles );

		var rigs = new Dictionary<int, List<(string path, W2Rig rig)>>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var rig = W2Rig.Parse( entry.Bundle.Read( entry ) );
				if ( rig.BoneNames.Count == 0 ) continue;
				if ( !rigs.TryGetValue( rig.BoneNames.Count, out var l ) ) rigs[rig.BoneNames.Count] = l = new();
				l.Add( (path, rig) );
			}
			catch { }
		}

		var counts = new Dictionary<string, long>();
		void Count( string k, long n = 1 ) => counts[k] = counts.GetValueOrDefault( k ) + n;
		var failures = new Dictionary<string, (long n, string example)>();
		void Fail( string k, string where ) { var (n, e) = failures.GetValueOrDefault( k ); failures[k] = (n + 1, n == 0 ? where : e); }
		var rigTallies = new SortedDictionary<string, Tally>();
		var histo = new SortedDictionary<string, long[]>();
		var smooth = new SortedDictionary<string, List<double>>();
		var steps = new List<float>();
		double worstNorm = 0; string worstWhere = "";
		long overTol = 0, quats = 0, stepsOver90 = 0;
		var loopDiffs = new List<float>();
		long animations = 0, decoded = 0, withTracks = 0, tiledExact = 0, overlaps = 0, outOfRange = 0, trailing = 0, gridMismatch = 0, gridChecked = 0, gridCeil = 0, gridFrames = 0, gridRound = 0;
		long noRigCandidate = 0, rigAnimations = 0;
		var rigScore = new List<double>();
		var poseScore = new List<double>();
		int sets = 0;

		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && sets >= max ) break;
			sets++;
			W2Anims set;
			try { set = W2Anims.Parse( entry.Bundle.Read( entry ) ); }
			catch ( Exception ex ) { Fail( "set parse: " + ex.Message, path ); continue; }

			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }

			foreach ( var anim in set.Animations )
			{
				animations++;
				AnimBoneTrack[] table; byte[] data; AnimOrientationMethod method;
				try
				{
					table = anim.ReadTrackTable();
					if ( table.Length == 0 ) { Count( "animation without buffer/tracks" ); continue; }
					data = anim.ReadData( Read );
					method = anim.OrientationMethod;
				}
				catch ( Exception ex ) { Fail( "buffer read: " + ex.Message, $"{path} {anim.Name}" ); continue; }

				var where = $"{path} '{anim.Name}'";
				var frameCount = anim.FrameCount;
				var duration = anim.Duration;
				var empty3 = new TrackKeys<Vector3>( Array.Empty<float>(), Array.Empty<Vector3>() );
				var emptyQ = new TrackKeys<Quaternion>( Array.Empty<float>(), Array.Empty<Quaternion>() );
				var dec = new DecodedAnimation
				{
					Duration = duration, Dt = 0, NumFrames = frameCount,
					Positions = new TrackKeys<Vector3>[table.Length], Orientations = new TrackKeys<Quaternion>[table.Length], Scales = new TrackKeys<Vector3>[table.Length],
				};
				bool ok = true;

				// every track must lie inside the data; the distinct ranges should tile it
				var ranges = new HashSet<(int a, int e)>();
				for ( var i = 0; i < table.Length; i++ )
				{
					var tr = table[i];
					foreach ( var (kind, t) in new[] { ("pos", tr.Position), ("ori", tr.Orientation), ("sca", tr.Scale) } )
					{
						var key = kind == "ori" ? $"ori {method} c{t.Compression}" : $"{kind} c{t.Compression}";
						Count( $"tracks {key}" );
						if ( t.NumFrames == 0 ) { Count( $"tracks {key} with 0 frames" ); continue; }
						var size = kind == "ori" ? W2Animation.OrientationKeySize( method, t.Compression ) : W2Animation.VectorKeySize( t.Compression );
						if ( size < 0 ) { Fail( $"unsupported mode {key}", where ); ok = false; continue; }
						var end = (long)t.Address + (long)size * t.NumFrames;
						if ( end > data.Length ) { outOfRange++; Fail( $"track out of range {key}", $"{where} bone {i} addr {t.Address} frames {t.NumFrames} size {size} data {data.Length} (bones {table.Length}, animation frames {frameCount})" ); ok = false; continue; }
						ranges.Add( (t.Address, (int)end) );
						if ( t.NumFrames > 1 )
						{
							var expect = t.Dt > 0 ? (int)Math.Ceiling( duration / t.Dt - 1e-3 ) + 1 : -1;
							gridChecked++;
							if ( expect == t.NumFrames ) gridCeil++; else if ( t.NumFrames == frameCount ) gridFrames++; else if ( t.NumFrames == (int)Math.Round( duration / t.Dt ) + 1 || t.NumFrames == (int)Math.Floor( duration / t.Dt + 1e-3 ) + 1 ) gridRound++; else gridMismatch++;
						}
					}
				}

				// float tracks (facial weights) start right behind the bone data
				var floatTable = anim.ReadFloatTrackTable();
				var floatBase = 0;
				foreach ( var t in floatTable )
				{
					Count( $"float tracks c{t.Compression}" );
					if ( t.NumFrames == 0 ) continue;
					var size = t.Compression switch { 0 => 4, 1 => 3, 2 => 2, _ => -1 };
					if ( size < 0 ) { Fail( $"unsupported float track c{t.Compression}", where ); ok = false; continue; }
					var end = (long)floatBase + t.Address + (long)size * t.NumFrames;
					if ( end > data.Length ) { outOfRange++; Fail( $"float track out of range c{t.Compression}", where ); ok = false; continue; }
					ranges.Add( (floatBase + t.Address, (int)end) );
				}

				// the union of all track ranges should cover the data exactly (tracks may share bytes)
				var ord = ranges.OrderBy( r => r.a ).ThenBy( r => r.e ).ToList();
				bool overlap = false;
				var cursor = 0;
				long covered = 0;
				foreach ( var (a, e) in ord ) { if ( a < cursor ) overlap = true; covered += Math.Max( 0, e - Math.Max( a, cursor ) ); cursor = Math.Max( cursor, e ); }
				if ( overlap ) overlaps++;
				if ( covered < data.Length ) { trailing++; Count( "bytes not covered by any track", data.Length - covered ); }
				else tiledExact++;
				withTracks++;
				if ( !ok ) continue;

				try
				{
					for ( var i = 0; i < table.Length; i++ )
					{
						dec.Positions[i] = table[i].Position.NumFrames > 0 ? W2Animation.DecodeVectors( data, table[i].Position, duration ) : empty3;
						dec.Scales[i] = table[i].Scale.NumFrames > 0 ? W2Animation.DecodeVectors( data, table[i].Scale, duration ) : empty3;
						dec.Orientations[i] = table[i].Orientation.NumFrames > 0 ? W2Animation.DecodeOrientations( data, table[i].Orientation, method, duration, false ) : emptyQ;
					}
				}
				catch ( Exception ex ) { Fail( "decode: " + ex.Message, where ); continue; }

				decoded++;

				// position and scale smoothness: second differences against first differences (about 1 or more for noise, well below 1 for a smooth curve)
				for ( var i = 0; i < table.Length; i++ )
					foreach ( var (kind, keys, comp) in new[] { ("position", dec.Positions[i], table[i].Position.Compression), ("scale", dec.Scales[i], table[i].Scale.Compression) } )
					{
						if ( keys.Values.Length < 4 ) continue;
						double d1 = 0, d2 = 0;
						var allFinite = true;
						for ( var f = 1; f < keys.Values.Length; f++ )
						{
							d1 += Vector3.Distance( keys.Values[f], keys.Values[f - 1] );
							if ( f > 1 ) d2 += (keys.Values[f] - 2 * keys.Values[f - 1] + keys.Values[f - 2]).Length();
							allFinite &= double.IsFinite( d1 + d2 );
						}

						if ( !allFinite || d1 < 1e-6 ) continue;
						var k = $"{kind} c{comp}";
						if ( !smooth.TryGetValue( k, out var l ) ) smooth[k] = l = new();
						l.Add( d2 / d1 );
					}

				// quaternion norms and continuity
				for ( var i = 0; i < table.Length; i++ )
				{
					var keys = dec.Orientations[i];
					var tag = $"{method} c{table[i].Orientation.Compression}";
					for ( var f = 0; f < keys.Values.Length; f++ )
					{
						var q = keys.Values[f];
						var len = q.Length();
						quats++;
						if ( !float.IsFinite( len ) ) { overTol++; Count( $"non-finite quaternion: {tag}" ); continue; }
						var err = Math.Abs( len - 1 );
						if ( err > 0.01 ) { overTol++; Count( $"length off by >1%: {tag}" ); if ( err > 0.1 ) Count( $"length off by >10%: {tag}" ); if ( err > 0.9 ) Count( $"length off by >90% (length near 0 or 2, e.g. all-zero bytes): {tag}" ); }
						if ( err > worstNorm ) { worstNorm = err; worstWhere = $"{where} bone {i} key {f} ({tag})"; }
						if ( f > 0 )
						{
							var a = Angle( Quaternion.Normalize( keys.Values[f - 1] ), Quaternion.Normalize( q ) );
							steps.Add( (float)a );
							if ( a > Math.PI / 2 ) { stepsOver90++; Count( $"key-to-key step >90 deg: {tag}" ); }
						}
					}

					if ( anim.Name.Contains( "loop", StringComparison.OrdinalIgnoreCase ) && keys.Values.Length > 2 )
						loopDiffs.Add( (float)Angle( Quaternion.Normalize( keys.Values[0] ), Quaternion.Normalize( keys.Values[^1] ) ) );
				}

				// rig bind comparison (first frame): the rig is not named in the set, so take the same-bone-count rig that matches best
				if ( !rigs.TryGetValue( table.Length, out var candidates ) ) { noRigCandidate++; continue; }
				rigAnimations++;
				var pose = new BoneFrame[table.Length];
				for ( var i = 0; i < table.Length; i++ ) pose[i] = dec.Sample( i, 0 );
				W2Rig? best = null;
				var bestMatches = -1;
				foreach ( var (_, rig) in candidates )
				{
					var m = 0;
					for ( var i = 0; i < table.Length; i++ ) if ( BoneMatches( pose[i], rig.LocalBind[i] ) ) m++;
					if ( m > bestMatches ) { bestMatches = m; best = rig; }
				}

				rigScore.Add( bestMatches / (double)table.Length );
				if ( anim.Name.Contains( "tpose", StringComparison.OrdinalIgnoreCase ) || anim.Name.Contains( "t_pose", StringComparison.OrdinalIgnoreCase ) ) poseScore.Add( bestMatches / (double)table.Length );
				for ( var i = 0; i < table.Length; i++ )
				{
					var bind = best!.LocalBind[i];
					var shifted = best.LocalBind[(i + 1) % table.Length];
					void Add( string k, bool has, bool hit, bool baseline )
					{
						if ( !has ) return;
						if ( !rigTallies.TryGetValue( k, out var t ) ) rigTallies[k] = t = new Tally();
						t.Total++;
						if ( hit ) t.Matched++;
						if ( baseline ) t.Baseline++;
					}

					var p = table[i].Position;
					Add( $"position c{p.Compression} {Keys( p.NumFrames )}", p.NumFrames > 0, Vector3.Distance( pose[i].Translation, bind.Translation ) < 0.02f, Vector3.Distance( pose[i].Translation, shifted.Translation ) < 0.02f );
					var o = table[i].Orientation;
					Add( $"orientation {method} c{o.Compression} {Keys( o.NumFrames )}", o.NumFrames > 0, Angle( pose[i].Rotation, bind.Rotation ) < 0.2, Angle( pose[i].Rotation, shifted.Rotation ) < 0.2 );
					var s = table[i].Scale;
					Add( $"scale c{s.Compression} {Keys( s.NumFrames )}", s.NumFrames > 0, Vector3.Distance( pose[i].Scale, bind.Scale ) < 0.05f, Vector3.Distance( pose[i].Scale, shifted.Scale ) < 0.05f );
					if ( o.NumFrames == 1 ) { var deg = Angle( pose[i].Rotation, bind.Rotation ) * 57.2958; var h = histo.TryGetValue( $"{method}", out var hh ) ? hh : histo[$"{method}"] = new long[7]; h[deg < 0.5 ? 0 : deg < 2 ? 1 : deg < 5 ? 2 : deg < 11.5 ? 3 : deg < 30 ? 4 : deg < 90 ? 5 : 6]++; }
					if ( Angle( bind.Rotation, Quaternion.Identity ) > 0.5 )
					{
						Add( "orientation q vs bind, bones with bind rotation > 28 deg", o.NumFrames > 0, Angle( pose[i].Rotation, bind.Rotation ) < 0.2, false );
						Add( "orientation conj(q) vs bind, same bones", o.NumFrames > 0, Angle( Quaternion.Conjugate( pose[i].Rotation ), bind.Rotation ) < 0.2, false );
					}
				}
			}
		}

		Console.WriteLine( $"{sets} sets, {animations} animations, {withTracks} buffers with tracks, {decoded} fully decoded" );
		foreach ( var (k, v) in counts.OrderBy( x => x.Key ) ) Console.WriteLine( $"  count {k}: {v}" );
		foreach ( var (k, v) in failures.OrderByDescending( x => x.Value.n ) ) Console.WriteLine( $"  FAIL {k}: {v.n}  e.g. {v.example}" );
		Console.WriteLine( $"Data coverage per buffer (bone tracks plus float tracks): fully covered {tiledExact}, with uncovered bytes {trailing}, buffers where track ranges overlap (shared bytes) {overlaps}, tracks outside the data {outOfRange}" );
		Console.WriteLine( $"Key counts of {gridChecked} multi-key tracks: ceil( duration / dt ) + 1 = {gridCeil}; equals the animation frame count = {gridFrames}; round/floor( duration / dt ) + 1 = {gridRound}; none of these = {gridMismatch}" );
		Console.WriteLine( $"Quaternions (raw, before normalising): {quats}, worst | length - 1 | {worstNorm:G4} at {worstWhere}; over 1%: {overTol} ({(quats == 0 ? 0 : 100.0 * overTol / quats):F4}%)" );
		if ( steps.Count > 0 )
		{
			steps.Sort();
			Console.WriteLine( $"Key-to-key rotation step (deg): median {steps[steps.Count / 2] * 57.2958:F2}, p99 {steps[(int)(steps.Count * 0.99)] * 57.2958:F2}, p99.99 {steps[(int)(steps.Count * 0.9999)] * 57.2958:F2}, max {steps[^1] * 57.2958:F1}; steps over 90 deg: {stepsOver90} of {steps.Count}" );
		}

		if ( loopDiffs.Count > 0 )
		{
			loopDiffs.Sort();
			Console.WriteLine( $"Loop animations (name contains 'loop'), first vs last key rotation (deg), {loopDiffs.Count} tracks: median {loopDiffs[loopDiffs.Count / 2] * 57.2958:F2}, p90 {loopDiffs[(int)(loopDiffs.Count * 0.9)] * 57.2958:F2}" );
		}

		Console.WriteLine( $"Rig bind comparison at frame 0 ({rigAnimations} animations with a same-bone-count rig, {noRigCandidate} without; per-animation best rig; hit = translation within 2 cm / rotation within 11.5 deg / scale within 0.05 of the rig's local bind; 'chance' compares with the next bone's bind):" );
		foreach ( var (k, t) in rigTallies ) Console.WriteLine( $"  {k,-44} bones {t.Total,9}  hit {100.0 * t.Matched / t.Total,6:F1}%  chance {100.0 * t.Baseline / t.Total,6:F1}%" );
		foreach ( var (k, l) in smooth ) { l.Sort(); Console.WriteLine( $"  smoothness ratio (sum |2nd diff| / sum |1st diff|), multi-key {k}: tracks {l.Count}, median {l[l.Count / 2]:F3}, p90 {l[(int)(l.Count * 0.9)]:F3}" ); }
		foreach ( var (k, h) in histo ) Console.WriteLine( $"  single-key orientation angle to bind, {k}: <0.5deg {h[0]}, <2 {h[1]}, <5 {h[2]}, <11.5 {h[3]}, <30 {h[4]}, <90 {h[5]}, >=90 {h[6]}" );
		if ( poseScore.Count > 0 ) { poseScore.Sort(); Console.WriteLine( $"  animations named *tpose*/*t_pose* ({poseScore.Count}): fraction of bones matching the best rig bind (translation and rotation together): median {poseScore[poseScore.Count / 2]:P0}, p10 {poseScore[(int)(poseScore.Count * 0.1)]:P0}, p90 {poseScore[(int)(poseScore.Count * 0.9)]:P0}" ); }
		if ( rigScore.Count > 0 )
		{
			rigScore.Sort();
			Console.WriteLine( $"  animations with at least 95% of bones matching the best rig bind: {rigScore.Count( s => s >= 0.95 )} of {rigScore.Count}" );
			Console.WriteLine( $"  per-animation fraction of bones matching the best rig: median {rigScore[rigScore.Count / 2]:P0}, p10 {rigScore[(int)(rigScore.Count * 0.1)]:P0}, p90 {rigScore[(int)(rigScore.Count * 0.9)]:P0}" );
		}

		return failures.Count == 0 && overTol == 0 ? 0 : 1;
	}

	static string Keys( int n ) => n > 1 ? "multi-key" : "1 key";

	static bool BoneMatches( BoneFrame f, RigTransform b ) => Vector3.Distance( f.Translation, b.Translation ) < 0.02f && Angle( f.Rotation, b.Rotation ) < 0.2;
}
