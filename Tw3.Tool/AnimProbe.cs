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
				// The shipped decode (raw quaternion lengths kept); animations whose streamed part is missing or not track data get fallback poses and are counted, not failed.
				DecodedAnimation dec;
				try { dec = anim.Decode( Read, false ); }
				catch ( Exception ex ) { Fail( "decode: " + ex.Message, where ); continue; }
				Count( $"animations with stream state {dec.Stream}" );
				Count( "tracks served by the fallback pose", dec.FallbackTracks );
				Count( "tracks left empty", dec.EmptyTracks );
				var streamHandled = dec.Stream is AnimStreamState.Missing or AnimStreamState.Unusable;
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
						if ( end > data.Length ) { outOfRange++; if ( streamHandled ) { Count( $"track outside the data, replaced by fallback pose {key}" ); continue; } Fail( $"track out of range {key}", $"{where} bone {i} addr {t.Address} frames {t.NumFrames} size {size} data {data.Length} (bones {table.Length}, animation frames {frameCount})" ); ok = false; continue; }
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
					if ( end > data.Length ) { outOfRange++; if ( streamHandled ) { Count( $"float track outside the data, replaced by fallback pose c{t.Compression}" ); continue; } Fail( $"float track out of range c{t.Compression}", where ); ok = false; continue; }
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

		return failures.Count == 0 ? 0 : 1; // keys off unit length are reported above: a handful are genuine non-unit data (component-wise interpolated keys)
	}

	static string Keys( int n ) => n > 1 ? "multi-key" : "1 key";

	static bool BoneMatches( BoneFrame f, RigTransform b ) => Vector3.Distance( f.Translation, b.Translation ) < 0.02f && Angle( f.Rotation, b.Rotation ) < 0.2;
}


/// <summary>Tw3.Tool anim-bad: lists orientation tracks whose raw quaternions are far from unit length, and groups them by set, animation and bone.</summary>
static class AnimBad
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-bad [path filter] [max listed]
	public static int Run( string filter, int maxListed )
	{
		using var index = BundleIndex.Open( Bundles );
		var listed = 0;
		long badTracks = 0, tracks = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) && f.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				AnimBoneTrack[] table; byte[] data;
				try { table = anim.ReadTrackTable(); if ( table.Length == 0 ) continue; data = anim.ReadData( Read ); }
				catch { continue; }
				var method = anim.OrientationMethod;
				for ( var i = 0; i < table.Length; i++ )
				{
					var t = table[i].Orientation;
					if ( t.NumFrames <= 0 ) continue;
					tracks++;
					TrackKeys<Quaternion> keys;
					try { keys = W2Animation.DecodeOrientations( data, t, method, anim.Duration, false ); } catch { continue; }
					var worst = keys.Values.Max( q => Math.Abs( q.Length() - 1 ) );
					if ( !(worst > 0.01) && float.IsFinite( worst ) ) continue;
					badTracks++;
					if ( listed++ >= maxListed ) continue;
					var size = W2Animation.OrientationKeySize( method, t.Compression );
					var (inlineLength, nonStreamable, _) = anim.ReadSplit();
					var fallback = anim.ReadFallbackData();
					var viaFallback = new byte[inlineLength + fallback.Length];
					Array.Copy( data, viaFallback, inlineLength );
					fallback.CopyTo( viaFallback, inlineLength );
					string fb;
					try { fb = W2Animation.DecodeOrientations( viaFallback, t with { NumFrames = 1, Address = t.AddressFallback }, method, anim.Duration, false ).Values[0].Length().ToString( "F3" ); } catch { fb = "none"; }
					Console.Write( $"v{anim.BufferVersion} nonStream {nonStreamable} inline {inlineLength} fallbackLen {fallback.Length} fallbackKeyLen {fb} " );
					var hex = Convert.ToHexString( data.AsSpan( t.Address, Math.Min( size * Math.Min( t.NumFrames, 2 ), data.Length - t.Address ) ) );
					Console.WriteLine( $"{path} '{anim.Name}' bone {i}/{table.Length} {method} c{t.Compression} frames {t.NumFrames} addr {t.Address}/{t.AddressFallback} data {data.Length} worst {worst:F3} first {hex}" );
				}
			}
		}

		Console.WriteLine( $"{tracks} orientation tracks, {badTracks} with a raw length off by more than 1%" );
		return 0;
	}
}


/// <summary>Tw3.Tool anim-dump: the full track table of one animation with the inline and deferred byte counts.</summary>
static class AnimDump
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-dump <set path> <animation name> [first bone] [last bone]
	public static int Run( string path, string name, int first, int last )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( path ) );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var cache = new Dictionary<int, byte[]>();
		byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
		var table = anim.ReadTrackTable();
		var data = anim.ReadData( Read );
		var method = anim.OrientationMethod;
		for ( var ci = 0; ci < file.Chunks.Count; ci++ )
		{
			if ( file.Chunks[ci].TypeName != "CSkeletalAnimation" ) continue;
			var sa = Cr2wReader.ReadChunk( file, file.Chunks[ci], out _ );
			if ( ((sa.Get( "name" ) as Cr2wScalar)?.Text ?? "") != name ) continue;
			var bc = (int)((sa.Get( "animBuffer" ) as Cr2wScalar)?.Integer ?? 0) - 1;
			var bs = Cr2wReader.ReadChunk( file, file.Chunks[bc], out _ );
			Console.WriteLine( "  animation fields: " + string.Join( ", ", sa.Fields.Select( f => f.Name + "=" + (f.Value is Cr2wScalar s ? (s.Text ?? s.Integer + "/" + s.Real) : f.Value.GetType().Name) ) ) );
			Console.WriteLine( "  buffer fields: " + string.Join( ", ", bs.Fields.Where( f => f.Name != "bones" && f.Name != "data" ).Select( f => f.Name + "=" + (f.Value is Cr2wScalar s ? (s.Text ?? s.Integer + "/" + s.Real) : f.Value is Cr2wArray a ? "array[" + a.Items.Count + "]" : f.Value.GetType().Name) ) ) );
		}

		var (inlineLength, nonStreamable, deferredData) = anim.ReadSplit();
		Console.WriteLine( $"{name}: {table.Length} bones, frames {anim.FrameCount}, duration {anim.Duration:F3}, method {method}, inline {inlineLength} bytes, deferred {data.Length - inlineLength} bytes, nonStreamableBones {nonStreamable}, float tracks {anim.ReadFloatTrackTable().Length}" );
		for ( var i = Math.Max( 0, first ); i < table.Length && i <= last; i++ )
		{
			string D( string k, AnimTrack t )
			{
				if ( t.NumFrames == 0 ) return $"{k} none";
				var size = k == "ori" ? W2Animation.OrientationKeySize( method, t.Compression ) : W2Animation.VectorKeySize( t.Compression );
				var text = $"{k} c{t.Compression} n{t.NumFrames} dt{t.Dt:F3} @{t.Address}/{t.AddressFallback}";
				if ( size > 0 && t.Address + size <= data.Length )
				{
					var raw = k == "ori" ? W2Animation.DecodeOrientations( data, t, method, anim.Duration, false ).Values[0].Length() : 0;
					text += k == "ori" ? $" len0 {raw:F3}" : "";
				}

				return text;
			}

			Console.WriteLine( $"  {i}: {D( "pos", table[i].Position )} | {D( "ori", table[i].Orientation )} | {D( "sca", table[i].Scale )}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-bufs: which deferred buffer of a set an animation reads, and how every buffer of the same length would decode its streamable orientation tracks.</summary>
static class AnimBufs
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-bufs <set path> <animation name>
	public static int Run( string path, string name )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( path ) );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var (inlineLength, nonStreamable, deferredData) = anim.ReadSplit();
		Console.WriteLine( $"{name}: deferredData {deferredData}, inline {inlineLength}, nonStreamable {nonStreamable}; file buffers: {file.Buffers.Count}" );
		var table = anim.ReadTrackTable();
		var method = anim.OrientationMethod;
		var inline = anim.ReadData( n => Array.Empty<byte>() );
		foreach ( var b in file.Buffers )
		{
			byte[] bytes;
			try { bytes = index.Read( $"{path}.{b.Index}.buffer" ); } catch { continue; }
			var data = new byte[inlineLength + bytes.Length];
			Array.Copy( inline, data, inlineLength );
			bytes.CopyTo( data, inlineLength );
			int good = 0, total = 0;
			for ( var i = nonStreamable; i < table.Length; i++ )
			{
				var t = table[i].Orientation;
				if ( t.NumFrames <= 0 || (long)t.Address + (long)W2Animation.OrientationKeySize( method, t.Compression ) * t.NumFrames > data.Length ) continue;
				total++;
				var keys = W2Animation.DecodeOrientations( data, t, method, anim.Duration, false );
				if ( keys.Values.All( q => Math.Abs( q.Length() - 1 ) < 0.01 ) ) good++;
			}

			Console.WriteLine( $"  buffer index {b.Index} flags {b.Flags:X} size {bytes.Length} (mem {b.MemorySize} disk {b.DiskSize}): streamable ori tracks in range {total}, unit {good}{(b.Index == deferredData - 1 || deferredData > 0 && file.Buffers[deferredData - 1].Index == b.Index ? "  <== used" : "")}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-bufmap: per animation of a set, the deferred buffer it names, that buffer's size, and the size its tracks need.</summary>
static class AnimBufMap
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-bufmap <set path>
	public static int Run( string path )
	{
		using var index = BundleIndex.Open( Bundles );
		var file = Cr2wFile.Parse( index.Read( path ) );
		var set = W2Anims.Parse( index.Read( path ) );
		Console.WriteLine( $"{file.Buffers.Count} buffers: {string.Join( " ", file.Buffers.Select( b => $"{b.Index}:{b.MemorySize}" ) )}" );
		var k = 0;
		foreach ( var anim in set.Animations )
		{
			var (inlineLength, nonStreamable, deferredData) = anim.ReadSplit();
			var table = anim.ReadTrackTable();
			var method = anim.OrientationMethod;
			long need = 0;
			foreach ( var t in table )
			{
				need = Math.Max( need, (long)t.Position.Address + (long)Math.Max( 0, W2Animation.VectorKeySize( t.Position.Compression ) ) * t.Position.NumFrames );
				need = Math.Max( need, (long)t.Orientation.Address + (long)Math.Max( 0, W2Animation.OrientationKeySize( method, t.Orientation.Compression ) ) * t.Orientation.NumFrames );
				need = Math.Max( need, (long)t.Scale.Address + (long)Math.Max( 0, W2Animation.VectorKeySize( t.Scale.Compression ) ) * t.Scale.NumFrames );
			}

			var used = deferredData > 0 && deferredData <= file.Buffers.Count ? file.Buffers[deferredData - 1] : null;
			Console.WriteLine( $"[{k++}] {anim.Name}: deferredData {deferredData}{(used is null ? "" : $" -> index {used.Index} size {used.MemorySize}")}, inline {inlineLength}, tracks need {need - inlineLength} deferred bytes{(used is not null && used.MemorySize != need - inlineLength ? "  MISMATCH" : "")}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-hex: hex dump of a range of an animation's address space (inline bytes then deferred buffer).</summary>
static class AnimHex
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-hex <set path> <animation name> <address> <length>
	public static int Run( string path, string name, int address, int length )
	{
		using var index = BundleIndex.Open( Bundles );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var data = anim.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
		for ( var o = address; o < address + length && o < data.Length; o += 24 )
			Console.WriteLine( $"{o,6}: {Convert.ToHexString( data.AsSpan( o, Math.Min( 24, Math.Min( data.Length, address + length ) - o ) ) )}" );
		return 0;
	}
}


/// <summary>Tw3.Tool anim-shift: decodes the streamable orientation tracks of one animation with the data shifted by every offset in a range and counts the unit-length ones.</summary>
static class AnimShift
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-shift <set path> <animation name> <min shift> <max shift>
	public static int Run( string path, string name, int min, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var data = anim.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
		var (_, nonStreamable, _) = anim.ReadSplit();
		var table = anim.ReadTrackTable();
		var method = anim.OrientationMethod;
		for ( var s = min; s <= max; s++ )
		{
			int good = 0, total = 0;
			for ( var i = nonStreamable; i < table.Length; i++ )
			{
				var t = table[i].Orientation;
				if ( t.NumFrames <= 0 ) continue;
				var shifted = t with { Address = t.Address + s };
				var size = W2Animation.OrientationKeySize( method, t.Compression );
				if ( shifted.Address < 0 || (long)shifted.Address + (long)size * t.NumFrames > data.Length ) continue;
				total++;
				if ( W2Animation.DecodeOrientations( data, shifted, method, anim.Duration, false ).Values.All( q => Math.Abs( q.Length() - 1 ) < 0.01 ) ) good++;
			}

			if ( total > 0 && good * 4 > total ) Console.WriteLine( $"shift {s}: {good} of {total}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-fallback: decodes the fallback poses (<c>fallbackData</c> addressed by <c>dataAddrFallback</c>) of one animation next to its streamed tracks.</summary>
static class AnimFallback
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-fallback <set path> <animation name> [first bone] [last bone]
	public static int Run( string path, string name, int first, int last )
	{
		using var index = BundleIndex.Open( Bundles );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var table = anim.ReadTrackTable();
		var method = anim.OrientationMethod;
		var (inlineLength, nonStreamable, _) = anim.ReadSplit();
		var streamed = anim.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
		var fallback = anim.ReadFallbackData();
		var viaFallback = new byte[inlineLength + fallback.Length];
		Array.Copy( streamed, viaFallback, inlineLength );
		fallback.CopyTo( viaFallback, inlineLength );
		Console.WriteLine( $"{name}: version {anim.BufferVersion}, inline {inlineLength}, fallbackData {fallback.Length}, streamed {streamed.Length - inlineLength}, nonStreamable {nonStreamable}" );
		for ( var i = Math.Max( nonStreamable, first ); i < table.Length && i <= last; i++ )
		{
			var o = table[i].Orientation;
			var key1 = o with { NumFrames = 1, Address = o.AddressFallback };
			string Len( byte[] d, AnimTrack t )
			{
				try { var q = W2Animation.DecodeOrientations( d, t, method, anim.Duration, false ).Values[0]; return $"{q.Length():F3} ({q.X:F2} {q.Y:F2} {q.Z:F2} {q.W:F2})"; } catch { return "out of range"; }
			}

			Console.WriteLine( $"  bone {i}: ori frames {o.NumFrames} streamed first key {Len( streamed, o with { NumFrames = 1 } )} | fallback key {Len( viaFallback, key1 )}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-find: finds where a window of an animation's data bytes also occurs in the other animations and buffers of the same set.</summary>
static class AnimFind
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-find <set path> <animation name> <address> <length>
	public static int Run( string path, string name, int address, int length )
	{
		using var index = BundleIndex.Open( Bundles );
		var set = W2Anims.Parse( index.Read( path ) );
		var file = Cr2wFile.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var data = anim.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
		var window = data.AsSpan( address, length ).ToArray();
		foreach ( var other in set.Animations )
		{
			var (inlineLength, _, deferred) = other.ReadSplit();
			var all = other.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
			for ( var o = 0; o + length <= all.Length; o++ )
				if ( all.AsSpan( o, length ).SequenceEqual( window ) && !(other == anim && o == address) )
					Console.WriteLine( $"found in '{other.Name}' at {o} ({(o < inlineLength ? "inline" : "deferred +" + (o - inlineLength))}), inline {inlineLength}, deferredData {deferred}" );
			var fb = other.ReadFallbackData();
			for ( var o = 0; o + length <= fb.Length; o++ )
				if ( fb.AsSpan( o, length ).SequenceEqual( window ) ) Console.WriteLine( $"found in fallbackData of '{other.Name}' at {o}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-keys: the raw orientation keys of one bone of one animation (hex, decoded components, raw length).</summary>
static class AnimKeys
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-keys <set path> <animation name> <bone> [max keys]
	public static int Run( string path, string name, int bone, int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var set = W2Anims.Parse( index.Read( path ) );
		var anim = set.Animations.First( a => a.Name == name );
		var data = anim.ReadData( n => index.Read( $"{path}.{n}.buffer" ) );
		var t = anim.ReadTrackTable()[bone].Orientation;
		var method = anim.OrientationMethod;
		var size = W2Animation.OrientationKeySize( method, t.Compression );
		var keys = W2Animation.DecodeOrientations( data, t, method, anim.Duration, false );
		Console.WriteLine( $"{name} bone {bone}: {method} c{t.Compression} frames {t.NumFrames} dt {t.Dt:F4} addr {t.Address}" );
		for ( var i = 0; i < keys.Values.Length && i < max; i++ )
		{
			var q = keys.Values[i];
			Console.WriteLine( $"  {i,3} t {keys.Times[i]:F3}  {Convert.ToHexString( data.AsSpan( t.Address + i * size, size ) )}  ({q.X:F4} {q.Y:F4} {q.Z:F4} {q.W:F4}) len {q.Length():F4}" );
		}

		return 0;
	}
}


/// <summary>Tw3.Tool anim-junk: counts, per animation, how often the start of the deferred buffer looks like serialized property headers (u16 name, u16 type, u32 size 8) and cross-tabulates with orientation tracks that fail the unit-length test.</summary>
static class AnimJunk
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-junk
	public static int Run()
	{
		using var index = BundleIndex.Open( Bundles );
		var histogram = new SortedDictionary<int, (long all, long withBadTracks)>();
		long streams = 0;
		var zeroBuckets = new long[6];
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				var (inlineLength, _, deferred) = anim.ReadSplit();
				if ( deferred <= 0 ) continue;
				byte[] data;
				try { data = anim.ReadData( Read ); } catch { continue; }
				streams++;
				var matches = W2Animation.CountPropertyHeaders( data, inlineLength );
				var bad = false;
				var method = anim.OrientationMethod;
				foreach ( var t in anim.ReadTrackTable() )
				{
					var o = t.Orientation;
					if ( o.NumFrames <= 0 || o.Address < inlineLength ) continue;
					try { bad |= W2Animation.DecodeOrientations( data, o, method, anim.Duration, false ).Values.Any( q => Math.Abs( q.Length() - 1 ) > 0.1 ); } catch { }
				}

				var zeros = 0;
				for ( var z = inlineLength; z < data.Length; z++ ) if ( data[z] == 0 ) zeros++;
				var zeroFraction = data.Length > inlineLength ? (double)zeros / (data.Length - inlineLength) : 0;
				zeroBuckets[zeroFraction >= 1 ? 5 : zeroFraction > 0.9 ? 4 : zeroFraction > 0.75 ? 3 : zeroFraction > 0.5 ? 2 : zeroFraction > 0.25 ? 1 : 0]++;
				if ( zeroFraction >= 0.99 ) Console.WriteLine( $"  zero-filled stream ({zeroFraction:P1}): {path} '{anim.Name}', stream {data.Length - inlineLength} bytes" );
				var key = Math.Min( matches, 20 );
				var (all, withBad) = histogram.GetValueOrDefault( key );
				histogram[key] = (all + 1, withBad + (bad ? 1 : 0));
				if ( matches > 0 || bad ) Console.WriteLine( $"  {matches,3} header matches, streamed orientation tracks with a key off by >10%: {(bad ? "yes" : "no ")}  {path} '{anim.Name}'" );
			}
		}

		Console.WriteLine( $"{streams} animations with a deferred buffer; histogram of property-header matches in the first bytes of the buffer (matches: animations, of which with off-unit streamed orientation keys):" );
		foreach ( var (k, v) in histogram ) Console.WriteLine( $"  {k}{(k == 20 ? "+" : "")}: {v.all}, {v.withBadTracks}" );
		Console.WriteLine( $"  zero-byte fraction of the stream: <25% {zeroBuckets[0]}, <50% {zeroBuckets[1]}, <75% {zeroBuckets[2]}, <90% {zeroBuckets[3]}, <100% {zeroBuckets[4]}, exactly 100% {zeroBuckets[5]}" );
		return 0;
	}
}


/// <summary>
/// Tw3.Tool anim-quant: how the three position/scale precisions relate to the rig's bind translation. For single-key tracks that agree with the bind within 2 cm it tallies, per compression,
/// the signed relative error of every component with |bind| above 1 mm: a truncating "top bytes of a float32" format must give errors in (-2^-m, 0] (m = mantissa bits kept) in magnitude terms.
/// </summary>
static class AnimQuant
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-quant [max sets]
	public static int Run( int max )
	{
		using var index = BundleIndex.Open( Bundles );
		var rigs = new Dictionary<int, List<W2Rig>>();
		foreach ( var (_, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var rig = W2Rig.Parse( entry.Bundle.Read( entry ) );
				if ( rig.BoneNames.Count == 0 ) continue;
				if ( !rigs.TryGetValue( rig.BoneNames.Count, out var l ) ) rigs[rig.BoneNames.Count] = l = new();
				l.Add( rig );
			}
			catch { }
		}

		// per compression: [0] components tested, [1] decoded magnitude below bind and within 2^-m (truncation), [2] above bind, [3] below by more than 2^-m, [4] exactly equal
		var tally = new SortedDictionary<int, long[]>();
		var boneHits = new SortedDictionary<string, long[]>();
		var sets = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( max > 0 && sets++ >= max ) break;
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				AnimBoneTrack[] table; byte[] data;
				try { table = anim.ReadTrackTable(); if ( table.Length == 0 || !rigs.TryGetValue( table.Length, out var cands ) ) continue; data = anim.ReadData( Read ); }
				catch { continue; }
				if ( anim.BufferVersion < 0 ) continue;
				var rigList = rigs[table.Length];
				W2Rig? best = null; var bestHits = -1;
				foreach ( var rig in rigList )
				{
					var hits = 0;
					for ( var i = 0; i < table.Length; i++ )
					{
						var p = table[i].Position;
						if ( p.NumFrames != 1 ) continue;
						try { if ( Vector3.Distance( W2Animation.DecodeVectors( data, p, 0 ).Values[0], rig.LocalBind[i].Translation ) < 0.02f ) hits++; } catch { }
					}

					if ( hits > bestHits ) { bestHits = hits; best = rig; }
				}

				if ( best is null || bestHits < table.Length / 2 ) continue;
				var names = best.BoneNames;
				for ( var i = 0; i < table.Length; i++ )
				{
					var p = table[i].Position;
					if ( p.NumFrames != 1 || p.Compression > 2 ) continue;
					Vector3 v;
					try { v = W2Animation.DecodeVectors( data, p, 0 ).Values[0]; } catch { continue; }
					var bind = best.LocalBind[i].Translation;
					var hit = Vector3.Distance( v, bind ) < 0.02f;
					if ( p.Compression == 1 )
					{
						var key = names[i].Length > 14 ? names[i][..14] : names[i];
						if ( !boneHits.TryGetValue( key, out var bh ) ) boneHits[key] = bh = new long[2];
						bh[0]++; if ( hit ) bh[1]++;
					}

					if ( !hit ) continue;
					var bits = p.Compression switch { 0 => 23, 1 => 15, _ => 7 };
					if ( !tally.TryGetValue( p.Compression, out var t ) ) tally[p.Compression] = t = new long[5];
					foreach ( var (d, b) in new[] { (v.X, bind.X), (v.Y, bind.Y), (v.Z, bind.Z) } )
					{
						if ( Math.Abs( b ) < 1e-3f ) continue;
						t[0]++;
						var r = (Math.Abs( d ) - Math.Abs( b )) / Math.Abs( b );
						if ( r == 0 ) t[4]++;
						else if ( r > 0 ) t[2]++;
						else if ( r > -Math.Pow( 2, -bits ) * 1.0001 ) t[1]++;
						else t[3]++;
					}
				}
			}
		}

		foreach ( var (c, t) in tally )
			Console.WriteLine( $"compression {c}: {t[0]} components; exactly equal to the bind {t[4]}; magnitude below bind within one step (truncation) {t[1]}; above bind {t[2]}; below by more than one step {t[3]}" );
		Console.WriteLine( "compression 1 single-key position tracks: bind agreement (within 2 cm) by bone name, most frequent bones:" );
		foreach ( var (k, v) in boneHits.OrderByDescending( x => x.Value[0] ).Take( 14 ) ) Console.WriteLine( $"  {k,-16} tracks {v[0],6}  agree {100.0 * v[1] / v[0],5:F1}%" );
		return 0;
	}
}


/// <summary>
/// Tw3.Tool anim-sign: tests the sign rule of the AsFloat orientation method (w = sqrt( 1 - x² - y² - z² ), negated when the lowest bit of the stored z is set) per compression.
/// For single-key tracks it rebuilds both signs and counts, per stored low bit, which one lies within 11.5 degrees of the rig's bind rotation of that bone.
/// </summary>
static class AnimSign
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	static double Angle( Quaternion a, Quaternion b ) => 2 * Math.Acos( Math.Min( 1, Math.Abs( Quaternion.Dot( a, b ) ) ) );

	// Tw3.Tool anim-sign
	public static int Run()
	{
		using var index = BundleIndex.Open( Bundles );
		var rigs = new Dictionary<int, List<W2Rig>>();
		foreach ( var (_, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var rig = W2Rig.Parse( entry.Bundle.Read( entry ) );
				if ( rig.BoneNames.Count == 0 ) continue;
				if ( !rigs.TryGetValue( rig.BoneNames.Count, out var l ) ) rigs[rig.BoneNames.Count] = l = new();
				l.Add( rig );
			}
			catch { }
		}

		// key: compression * 2 + lowBit; value: [tracks, only the rule's sign near the bind, only the opposite sign near the bind, both, neither]
		var tally = new SortedDictionary<int, long[]>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				if ( anim.OrientationMethod != AnimOrientationMethod.AsFloatXyzSignedWInLastBit ) continue;
				AnimBoneTrack[] table; byte[] data;
				try { table = anim.ReadTrackTable(); if ( table.Length == 0 || !rigs.TryGetValue( table.Length, out var cands ) ) continue; data = anim.ReadData( Read ); }
				catch { continue; }
				W2Rig? best = null; var bestHits = -1;
				foreach ( var rig in rigs[table.Length] )
				{
					var hits = 0;
					for ( var i = 0; i < table.Length; i++ )
					{
						var p = table[i].Position;
						if ( p.NumFrames != 1 ) continue;
						try { if ( Vector3.Distance( W2Animation.DecodeVectors( data, p, 0 ).Values[0], rig.LocalBind[i].Translation ) < 0.02f ) hits++; } catch { }
					}

					if ( hits > bestHits ) { bestHits = hits; best = rig; }
				}

				if ( best is null ) continue;
				for ( var i = 0; i < table.Length; i++ )
				{
					var multi = table[i].Orientation;
					if ( multi.NumFrames > 3 && W2Animation.VectorKeySize( multi.Compression ) > 0 && multi.Address + (long)multi.NumFrames * W2Animation.VectorKeySize( multi.Compression ) <= data.Length )
					{
						var keys = W2Animation.DecodeOrientations( data, multi, AnimOrientationMethod.AsFloatXyzSignedWInLastBit, 0, false ).Values;
						var ks = W2Animation.VectorKeySize( multi.Compression );
						var zOffset = multi.Compression == 2 ? 2 : multi.Compression == 1 ? 3 : 4;
						double stepRule = 0, stepPlus = 0; var negatives = 0;
						for ( var f = 1; f < keys.Length; f++ )
						{
							var a = keys[f - 1]; var b = keys[f];
							stepRule += 2 * Math.Acos( Math.Min( 1, Math.Abs( Quaternion.Dot( a, b ) ) ) ) * (Quaternion.Dot( a, b ) >= 0 ? 1 : 1);
							var ap = new Quaternion( a.X, a.Y, a.Z, Math.Abs( a.W ) ); var bp = new Quaternion( b.X, b.Y, b.Z, Math.Abs( b.W ) );
							stepPlus += 2 * Math.Acos( Math.Min( 1, Math.Abs( Quaternion.Dot( ap, bp ) ) ) );
							if ( keys[f].W < 0 ) negatives++;
						}

						var mk = 100 + multi.Compression;
						if ( !tally.TryGetValue( mk, out var mt ) ) tally[mk] = mt = new long[5];
						mt[0]++; if ( negatives > 0 ) mt[1]++; if ( stepRule < stepPlus - 1e-6 ) mt[2]++; else if ( stepRule > stepPlus + 1e-6 ) mt[3]++;
					}

					var o = table[i].Orientation;
					if ( o.NumFrames != 1 ) continue;
					int size = W2Animation.VectorKeySize( o.Compression );
					if ( size < 0 || o.Address + size > data.Length ) continue;
					var q = W2Animation.DecodeOrientations( data, o, AnimOrientationMethod.AsFloatXyzSignedWInLastBit, 0, false ).Values[0];
					// the stored low bit: the lowest bit of the last byte-group of z in the track's own layout
					var lowByte = data[o.Address + size - (o.Compression == 2 ? 2 : o.Compression == 1 ? 3 : 4)];
					var lowBit = lowByte & 1;
					var plus = new Quaternion( q.X, q.Y, q.Z, Math.Abs( q.W ) );
					var minus = new Quaternion( q.X, q.Y, q.Z, -Math.Abs( q.W ) );
					var bind = best.LocalBind[i].Rotation;
					var nearPlus = Angle( plus, bind ) < 0.2;
					var nearMinus = Angle( minus, bind ) < 0.2;
					var key = o.Compression * 2 + lowBit;
					if ( !tally.TryGetValue( key, out var t ) ) tally[key] = t = new long[5];
					t[0]++;
					var ruleIsMinus = lowBit == 1;
					if ( nearPlus && nearMinus ) t[3]++;
					else if ( !nearPlus && !nearMinus ) t[4]++;
					else if ( nearMinus == ruleIsMinus ) t[1]++;
					else t[2]++;
				}
			}
		}

		foreach ( var (k, t) in tally.Where( x => x.Key < 100 ) ) Console.WriteLine( $"compression {k / 2}, stored low bit {k % 2}: single-key tracks {t[0]}; only the rule's sign near bind {t[1]}; only the opposite sign near bind {t[2]}; both {t[3]}; neither {t[4]}" );
		foreach ( var (k, t) in tally.Where( x => x.Key >= 100 ) ) Console.WriteLine( $"compression {k - 100}, multi-key tracks (over 3 keys): {t[0]}; with at least one negative w by the rule {t[1]}; of those, rule gives a smaller total step than always-positive w: {t[2]}, larger: {t[3]}" );
		return 0;
	}
}


/// <summary>Tw3.Tool anim-sign2: compares candidate rules for where the sign of w is stored in the AsFloat method (mean key-to-key rotation step over all multi-key c0 tracks).</summary>
static class AnimSign2
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-sign2
	public static int Run()
	{
		using var index = BundleIndex.Open( Bundles );
		var names = new[] { "z bit0 (current)", "x bit0", "y bit0", "z bit1", "x bit1", "y bit1", "always +", "always -" };
		var total = new double[names.Length];
		var better = new long[names.Length];
		long keys = 0, tracks = 0, flips = 0;
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				if ( anim.OrientationMethod != AnimOrientationMethod.AsFloatXyzSignedWInLastBit ) continue;
				AnimBoneTrack[] table; byte[] data;
				try { table = anim.ReadTrackTable(); data = anim.ReadData( Read ); } catch { continue; }
				foreach ( var tr in table )
				{
					var o = tr.Orientation;
					if ( o.Compression != 0 || o.NumFrames < 4 || (long)o.Address + 12L * o.NumFrames > data.Length ) continue;
					var q = new Quaternion[o.NumFrames][];
					var bits = new int[o.NumFrames][];
					for ( var f = 0; f < o.NumFrames; f++ )
					{
						var at = o.Address + f * 12;
						var x = BitConverter.ToUInt32( data, at ); var y = BitConverter.ToUInt32( data, at + 4 ); var z = BitConverter.ToUInt32( data, at + 8 );
						var fx = BitConverter.UInt32BitsToSingle( x ); var fy = BitConverter.UInt32BitsToSingle( y ); var fz = BitConverter.UInt32BitsToSingle( z );
						var w = MathF.Sqrt( MathF.Max( 0, 1 - fx * fx - fy * fy - fz * fz ) );
						bits[f] = new[] { (int)(z & 1), (int)(x & 1), (int)(y & 1), (int)((z >> 1) & 1), (int)((x >> 1) & 1), (int)((y >> 1) & 1), 0, 1 };
						q[f] = new[] { new Quaternion( fx, fy, fz, w ) };
					}

					var sums = new double[names.Length];
					for ( var c = 0; c < names.Length; c++ )
						for ( var f = 1; f < o.NumFrames; f++ )
						{
							var a = q[f - 1][0]; var b = q[f][0];
							if ( bits[f - 1][c] == 1 ) a = new Quaternion( a.X, a.Y, a.Z, -a.W );
							if ( bits[f][c] == 1 ) b = new Quaternion( b.X, b.Y, b.Z, -b.W );
							sums[c] += 2 * Math.Acos( Math.Min( 1, Math.Abs( Quaternion.Dot( a, b ) ) ) );
						}

					tracks++; keys += o.NumFrames - 1;
					for ( var c = 0; c < names.Length; c++ ) total[c] += sums[c];
					if ( sums[0] - sums[6] > 1e-3 ) { flips++; if ( flips <= 12 ) Console.WriteLine( $"  rule worse than always-positive: {path} '{anim.Name}' frames {o.NumFrames} step sums rule {sums[0]:F3} always+ {sums[6]:F3}, keys with z low bit set {Enumerable.Range( 0, o.NumFrames ).Count( f => bits[f][0] == 1 )}" ); }
					var bestIdx = Array.IndexOf( sums, sums.Min() );
					if ( sums.Max() - sums.Min() > 1e-3 ) better[bestIdx]++;
				}
			}
		}

		Console.WriteLine( $"tracks where the z-bit rule moves more than always-positive: {flips}" );
		Console.WriteLine( $"{tracks} multi-key compression-0 AsFloat tracks, {keys} steps" );
		for ( var c = 0; c < names.Length; c++ ) Console.WriteLine( $"  {names[c],-18} mean step {total[c] / keys:F5} rad; best rule for {better[c]} tracks" );
		return 0;
	}
}


/// <summary>Tw3.Tool anim-floats: which animation sets carry float tracks, their counts per animation, and the rigs whose <c>tracks</c> array (names of float tracks) has a matching length.</summary>
static class AnimFloats
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-floats [max listed]
	public static int Run( int maxListed )
	{
		using var index = BundleIndex.Open( Bundles );
		var rigTracks = new Dictionary<int, List<string>>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2rig", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				var skeleton = Cr2wReader.ReadChunk( file, file.Chunks[0], out _ );
				var tracks = skeleton.Get<Cr2wArray>( "tracks" )?.Items.Count ?? 0;
				if ( tracks > 0 ) { if ( !rigTracks.TryGetValue( tracks, out var l ) ) rigTracks[tracks] = l = new(); l.Add( path ); }
			}
			catch { }
		}

		Console.WriteLine( $"rigs with a tracks array, by length: {string.Join( ", ", rigTracks.OrderBy( x => x.Key ).Select( x => $"{x.Key}:{x.Value.Count}" ) )}" );
		var perSet = new Dictionary<string, (int anims, int withFloats, int maxCount)>();
		var counts = new SortedDictionary<int, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			foreach ( var anim in set.Animations )
			{
				var n = anim.ReadFloatTrackTable().Length;
				counts[n] = counts.GetValueOrDefault( n ) + 1;
				var (a, w, m) = perSet.GetValueOrDefault( path );
				perSet[path] = (a + 1, w + (n > 0 ? 1 : 0), Math.Max( m, n ));
			}
		}

		Console.WriteLine( $"float track count per animation: {string.Join( ", ", counts.Select( x => $"{x.Key}:{x.Value}" ) )}" );
		foreach ( var (p, v) in perSet.Where( x => x.Value.withFloats > 0 ).OrderByDescending( x => x.Value.withFloats ).Take( maxListed ) )
			Console.WriteLine( $"  {p}: {v.anims} animations, {v.withFloats} with float tracks, up to {v.maxCount}{(rigTracks.TryGetValue( v.maxCount, out var r ) ? "  rigs with that many tracks: " + string.Join( ", ", r.Take( 3 ) ) : "")}" );
		return 0;
	}
}


/// <summary>Tw3.Tool anim-fac: the float-track names of the face definitions (.w3fac, <c>floatTrackSkeleton.tracks</c>) and the value statistics of the float tracks of all mimic animation sets.</summary>
static class AnimFac
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	// Tw3.Tool anim-fac
	public static int Run()
	{
		using var index = BundleIndex.Open( Bundles );
		var counts = new SortedDictionary<int, int>();
		var firstNames = new Dictionary<int, string>();
		var distinctLists = new Dictionary<string, int>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w3fac", StringComparison.OrdinalIgnoreCase ) ) )
		{
			try
			{
				var file = Cr2wFile.Parse( entry.Bundle.Read( entry ) );
				for ( var i = 0; i < file.Chunks.Count; i++ )
				{
					if ( file.Chunks[i].TypeName != "CSkeleton" ) continue;
					var s = Cr2wReader.ReadChunk( file, file.Chunks[i], out _ );
					var tracks = s.Get<Cr2wArray>( "tracks" );
					if ( tracks is null ) continue;
					var nameList = string.Join( "|", tracks.Items.Select( t => (((Cr2wStruct)t).Get( "name" ) as Cr2wScalar)?.Text ) );
					distinctLists[nameList] = distinctLists.GetValueOrDefault( nameList ) + 1;
					counts[tracks.Items.Count] = counts.GetValueOrDefault( tracks.Items.Count ) + 1;
					if ( !firstNames.ContainsKey( tracks.Items.Count ) ) firstNames[tracks.Items.Count] = $"{path}: " + string.Join( " ", tracks.Items.Take( 12 ).Select( t => (((Cr2wStruct)t).Get( "name" ) as Cr2wScalar)?.Text ) );
				}
			}
			catch { }
		}

		Console.WriteLine( $".w3fac float-track skeletons by track count: {string.Join( ", ", counts.Select( x => $"{x.Key}:{x.Value}" ) )}" );
		Console.WriteLine( $"distinct float-track name lists over all .w3fac: {distinctLists.Count}; tail of the first: {string.Join( " ", distinctLists.Keys.First().Split( '|' ).TakeLast( 6 ) )}" );
		foreach ( var (k, v) in firstNames ) Console.WriteLine( $"  {k}: {v}" );

		long tracksTotal = 0, inRange = 0, singleKey = 0, multiKey = 0;
		double minValue = double.MaxValue, maxValue = double.MinValue;
		var boneCounts = new SortedDictionary<int, int>();
		var smoothness = new List<double>();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				if ( anim.ReadFloatTrackTable().Length < 100 ) continue;
				DecodedAnimation d;
				try { d = anim.Decode( Read ); } catch { continue; }
				boneCounts[d.BoneCount] = boneCounts.GetValueOrDefault( d.BoneCount ) + 1;
				foreach ( var t in d.FloatTracks )
				{
					tracksTotal++;
					if ( t.Values.Length <= 1 ) singleKey++; else multiKey++;
					foreach ( var v in t.Values ) { minValue = Math.Min( minValue, v ); maxValue = Math.Max( maxValue, v ); if ( v >= -0.001f && v <= 1.001f ) inRange++; }
					if ( t.Values.Length > 4 )
					{
						double d1 = 0, d2 = 0;
						for ( var i = 1; i < t.Values.Length; i++ ) { d1 += Math.Abs( t.Values[i] - t.Values[i - 1] ); if ( i > 1 ) d2 += Math.Abs( t.Values[i] - 2 * t.Values[i - 1] + t.Values[i - 2] ); }
						if ( d1 > 1e-4 ) smoothness.Add( d2 / d1 );
					}
				}
			}
		}

		smoothness.Sort();
		Console.WriteLine( $"mimic float tracks (animations with >=100 float tracks): {tracksTotal} tracks ({singleKey} single-key, {multiKey} multi-key); value range {minValue:F3} to {maxValue:F3}; keys inside [0,1]: {inRange}; bone tracks per animation: {string.Join( ", ", boneCounts.Select( x => $"{x.Key}:{x.Value}" ) )}" );
		if ( smoothness.Count > 0 ) Console.WriteLine( $"  smoothness ratio of multi-key float tracks: median {smoothness[smoothness.Count / 2]:F3}, p90 {smoothness[(int)(smoothness.Count * 0.9)]:F3} (over {smoothness.Count} tracks)" );
		return 0;
	}
}


/// <summary>
/// Tw3.Tool anim-plausible: counts, over every animation, the tracks that decode plausibly, once reading every track straight from its address (the decoder before the fallback fix, "raw")
/// and once through <see cref="W2Animation.Decode"/> ("decode"). Plausible: all keys finite; orientation raw length within 10% of 1 (all-zero bytes are an unset key, counted apart);
/// position components within 100 m and scale components in (0, 100]; float tracks finite.
/// </summary>
static class AnimPlausible
{
	const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	sealed class Counts
	{
		public long Animations, AnimationsFailed, PosTracks, PosOk, OriTracks, OriOk, OriStrictOk, OriZero, ScaleTracks, ScaleOk, FloatTracks, FloatOk, NoData, Fallback, Empty;
		public readonly Dictionary<string, long> Streams = new();
		public readonly Dictionary<string, long> BadBySet = new();
	}

	static bool Finite( Vector3 v ) => float.IsFinite( v.X ) && float.IsFinite( v.Y ) && float.IsFinite( v.Z );

	// Tw3.Tool anim-plausible [path filter]
	public static int Run( string filter )
	{
		using var index = BundleIndex.Open( Bundles );
		var shown = 0;
		var raw = new Counts();
		var decode = new Counts();
		foreach ( var (path, entry) in index.Files.Where( f => f.Key.EndsWith( ".w2anims", StringComparison.OrdinalIgnoreCase ) && f.Key.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var set = W2Anims.Parse( entry.Bundle.Read( entry ) );
			var cache = new Dictionary<int, byte[]>();
			byte[] Read( int n ) { if ( !cache.TryGetValue( n, out var d ) ) cache[n] = d = index.Read( $"{path}.{n}.buffer" ); return d; }
			foreach ( var anim in set.Animations )
			{
				var table = anim.ReadTrackTable();
				if ( table.Length == 0 ) continue;
				var method = anim.OrientationMethod;
				var data = anim.ReadData( Read );
				raw.Animations++; decode.Animations++;

				// raw: every track straight from its address
				foreach ( var (kind, pick) in new (string, Func<AnimBoneTrack, AnimTrack>)[] { ("pos", t => t.Position), ("ori", t => t.Orientation), ("sca", t => t.Scale) } )
					for ( var i = 0; i < table.Length; i++ )
					{
						var t = pick( table[i] );
						if ( t.NumFrames <= 0 ) continue;
						var size = kind == "ori" ? W2Animation.OrientationKeySize( method, t.Compression ) : W2Animation.VectorKeySize( t.Compression );
						if ( size < 0 || (long)t.Address + (long)size * t.NumFrames > data.Length ) { raw.NoData++; Total( raw, kind ); BadSet( raw, path ); continue; }
						if ( kind == "ori" ) Orientation( raw, data, t, method, anim.Duration, path, table[i] );
						else Vector( raw, W2Animation.DecodeVectors( data, t, 0 ).Values, kind );
					}

				foreach ( var ft in anim.ReadFloatTrackTable() )
				{
					raw.FloatTracks++;
					var size = ft.Compression switch { 0 => 4, 1 => 3, 2 => 2, _ => -1 };
					if ( ft.NumFrames <= 0 ) { raw.FloatOk++; continue; }
					if ( size < 0 || (long)ft.Address + (long)size * ft.NumFrames > data.Length ) { raw.NoData++; continue; }
					if ( W2Animation.DecodeFloats( data, ft, 0, 0 ).Values.All( float.IsFinite ) ) raw.FloatOk++;
				}

				// decode: through the shipped Decode
				DecodedAnimation d;
				try { d = anim.Decode( Read, false ); }
				catch ( Exception ex ) { decode.AnimationsFailed++; Console.WriteLine( $"  decode failed: {path} '{anim.Name}': {ex.Message}" ); continue; }
				decode.Streams[d.Stream.ToString()] = decode.Streams.GetValueOrDefault( d.Stream.ToString() ) + 1;
				decode.Fallback += d.FallbackTracks; decode.Empty += d.EmptyTracks;
				for ( var i = 0; i < d.BoneCount; i++ )
				{
					if ( table[i].Position.NumFrames > 0 ) { decode.PosTracks++; if ( d.Positions[i].Values.Length > 0 && d.Positions[i].Values.All( v => Finite( v ) && Math.Abs( v.X ) < 100 && Math.Abs( v.Y ) < 100 && Math.Abs( v.Z ) < 100 ) ) decode.PosOk++; else { BadSet( decode, path ); if ( Environment.GetEnvironmentVariable( "TW3_SHOW" ) == "1" && shown++ < 25 ) Console.WriteLine( $"  implausible position: {path} '{anim.Name}' bone {i} c{table[i].Position.Compression} frames {table[i].Position.NumFrames} first {d.Positions[i].Values.FirstOrDefault()} max {d.Positions[i].Values.Max( v => Math.Max( Math.Abs( v.X ), Math.Max( Math.Abs( v.Y ), Math.Abs( v.Z ) ) ) )}" ); } }
					if ( table[i].Scale.NumFrames > 0 ) { decode.ScaleTracks++; if ( d.Scales[i].Values.Length > 0 && d.Scales[i].Values.All( v => Finite( v ) && v.X > 0 && v.X <= 100 && v.Y > 0 && v.Y <= 100 && v.Z > 0 && v.Z <= 100 ) ) decode.ScaleOk++; else { BadSet( decode, path ); if ( Environment.GetEnvironmentVariable( "TW3_SHOW" ) == "1" && shown++ < 25 ) Console.WriteLine( $"  implausible scale: {path} '{anim.Name}' bone {i} c{table[i].Scale.Compression} frames {table[i].Scale.NumFrames} first {d.Scales[i].Values.FirstOrDefault()}" ); } }
					if ( table[i].Orientation.NumFrames > 0 )
					{
						decode.OriTracks++;
						var q = d.Orientations[i].Values;
						if ( q.Length > 0 && q.All( x => Math.Abs( x.Length() - 1 ) <= 0.1f ) ) { decode.OriOk++; if ( q.All( x => Math.Abs( x.Length() - 1 ) <= 0.01f ) ) decode.OriStrictOk++; } else BadSet( decode, path );
					}
				}

				decode.FloatTracks += d.FloatTracks.Length;
				decode.FloatOk += d.FloatTracks.Count( t => t.Values.All( float.IsFinite ) && t.Values.Length > 0 );
			}
		}

		Print( "raw (every track straight from its address, the decoder before the fix)", raw );
		Print( "decode (W2Animation.Decode with fallback poses)", decode );
		return 0;
	}

	static void Total( Counts c, string kind ) { if ( kind == "pos" ) c.PosTracks++; else if ( kind == "ori" ) c.OriTracks++; else c.ScaleTracks++; }
	static void BadSet( Counts c, string path ) => c.BadBySet[path] = c.BadBySet.GetValueOrDefault( path ) + 1;

	static void Vector( Counts c, Vector3[] values, string kind )
	{
		Total( c, kind );
		var ok = values.All( v => Finite( v ) && (kind == "pos" ? Math.Abs( v.X ) < 100 && Math.Abs( v.Y ) < 100 && Math.Abs( v.Z ) < 100 : v.X > 0 && v.X <= 100 && v.Y > 0 && v.Y <= 100 && v.Z > 0 && v.Z <= 100) );
		if ( ok ) { if ( kind == "pos" ) c.PosOk++; else c.ScaleOk++; }
	}

	static void Orientation( Counts c, byte[] data, AnimTrack t, AnimOrientationMethod method, float duration, string path, AnimBoneTrack bone )
	{
		c.OriTracks++;
		var size = W2Animation.OrientationKeySize( method, t.Compression );
		var allZero = method != AnimOrientationMethod.AsFloatXyzSignedWInLastBit && Enumerable.Range( 0, size * t.NumFrames ).All( k => data[t.Address + k] == 0 );
		if ( allZero ) { c.OriZero++; BadSet( c, path ); return; }
		var keys = W2Animation.DecodeOrientations( data, t, method, duration, false ).Values;
		if ( keys.All( q => Math.Abs( q.Length() - 1 ) <= 0.1f ) ) { c.OriOk++; if ( keys.All( q => Math.Abs( q.Length() - 1 ) <= 0.01f ) ) c.OriStrictOk++; }
		else BadSet( c, path );
	}

	static void Print( string title, Counts c )
	{
		Console.WriteLine( $"== {title}" );
		Console.WriteLine( $"  animations {c.Animations}, animations whose Decode threw {c.AnimationsFailed}" );
		Console.WriteLine( $"  position tracks {c.PosTracks}: plausible {c.PosOk} (not plausible {c.PosTracks - c.PosOk})" );
		Console.WriteLine( $"  orientation tracks {c.OriTracks}: plausible {c.OriOk} (within 1%: {c.OriStrictOk}; all-zero unset {c.OriZero}; not plausible {c.OriTracks - c.OriOk})" );
		Console.WriteLine( $"  scale tracks {c.ScaleTracks}: plausible {c.ScaleOk} (not plausible {c.ScaleTracks - c.ScaleOk})" );
		Console.WriteLine( $"  float tracks {c.FloatTracks}: finite {c.FloatOk}" );
		Console.WriteLine( $"  tracks without data (address outside the data): {c.NoData}; replaced by fallback pose {c.Fallback}; left empty {c.Empty}" );
		if ( c.Streams.Count > 0 ) Console.WriteLine( $"  stream states: {string.Join( ", ", c.Streams.Select( x => $"{x.Key} {x.Value}" ) )}" );
		foreach ( var (p, n) in c.BadBySet.OrderByDescending( x => x.Value ).Take( 14 ) ) Console.WriteLine( $"    implausible tracks in {p}: {n}" );
	}
}
