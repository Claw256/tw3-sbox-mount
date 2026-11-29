using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tw3.Archive;
using Tw3.CR2W;

// ShaderGenerator: the generation driver (record choice, pixel/vertex/masked tracing, then emission).
internal static class ShaderGenerator
{
	internal static ShaderMetaProbe.Rec? FindRecord( List<ShaderMetaProbe.Rec> recs, uint tag ) => recs.Where( r => r.Tag == tag && r.Keys[1] != 0 ).OrderBy( r => r.Offset ).FirstOrDefault();

	internal static string NormPath( string p ) => BundleIndex.NormalizePath( p ).ToLowerInvariant();

	/// <summary>The masked pass (tag 0x4023): the depth pre-pass whose discard conditions are the material alpha test (docs/SHADER_FORMULAS.md section 1.3).
	/// Traced with its own vertex stage and parameter layout; its kept discards are emitted into the colour shader under F_ALPHA_TEST.</summary>
	internal static ShaderModel GenTraceMask( ShaderMetaProbe.Cache c, MaterialGraphInfo gi, Dictionary<string, GraphParam> gp, ShaderMetaProbe.Rec rec, string? tw3Root = null, bool useDiskCache = true )
	{
		var fn = ParseIr( DisassemblePs( c, rec.Keys[1], tw3Root, useDiskCache ) );
		var tr = new Tracer( fn ) { ModelMemory = true };
		var nm = new SlotNamer();
		foreach ( var (name, slot) in rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
		foreach ( var ins in fn.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
		{
			var h = HandleOf( fn, ins.A[1] );
			if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
			foreach ( var ev in fn.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
		}
		var discards = new List<ExprNode>();
		var ids = new List<int>();
		foreach ( var d in fn.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) ) { discards.Add( tr.Opnd( d.A[1], d.AT[1] ) ); ids.Add( IsRef( d.A[1], out var sid ) ? sid : -1 ); }
		return new ShaderModel
		{
			Graph = rec.Path, Tag = rec.Tag, PsKey = rec.Keys[1], VsKey = rec.Keys[0], Params = gp, Nm = nm, Ps = fn, PsTracer = tr,
			Discards = discards, DiscardIds = ids, VsOut = GenVsOut( c, rec.Keys[0], tw3Root, useDiskCache ),
		};
	}

	static ShaderModel? BuildModel( ShaderMetaProbe.Cache c, BundleIndex index, List<ShaderMetaProbe.Rec> recs, uint tag, GenResult res, string? tw3Root, bool useDiskCache )
	{
		if ( recs.Count == 0 ) { res.Status = "failed"; res.Error = "graph has no shader records"; return null; }
		var rec = FindRecord( recs, tag );
		if ( rec is null ) { res.Status = "failed"; res.Error = $"no record with tag 0x{tag:X} and a pixel shader; tags: " + string.Join( ",", recs.Select( r => "0x" + r.Tag.ToString( "X" ) ).Distinct() ); return null; }

		var gi = ReadGraph( index, recs[0].Path );
		var gp = ReadGenParams( index, recs[0].Path );

		// pixel stage (memory modelled; terrain DS shaders unroll the 4-neighbour control-map loop)
		ulong dsKey = rec.Keys.Length > 4 ? rec.Keys[4] : 0;
		var psFn = ParseIr( DisassemblePs( c, rec.Keys[1], tw3Root, useDiskCache ) );
		var ps = new Tracer( psFn ) { ModelMemory = true };
		if ( dsKey != 0 || NormPath( rec.Path ).Contains( "terrain" ) )
		{
			ps.SetupLoop( 4 );
			if ( ps.Trip > 0 ) res.Notes.Add( $"unrolled pixel loop ({ps.Trip} iterations)" );
		}
		var nm = new SlotNamer();
		foreach ( var (name, slot) in rec.List2 ) { if ( gi.TexParams.Contains( name ) ) nm.TexNames[slot] = name; else nm.RowNames[slot] = name; }
		foreach ( var ins in psFn.All.Where( i => i.Callee.StartsWith( "dx.op.cbufferLoadLegacy" ) ) )
		{
			var h = HandleOf( psFn, ins.A[1] );
			if ( h != nm.MaterialCb || !int.TryParse( ins.A[2], out var row ) ) continue;
			foreach ( var ev in psFn.All.Where( e => e.Op == "extractvalue" && e.A[0] == "%" + ins.Id ) ) nm.RowComps[row] = nm.RowComps.GetValueOrDefault( row ) | 1 << ev.Idx;
		}
		var targets = new List<GenTarget>();
		foreach ( var g in psFn.All.Where( i => i.Callee.StartsWith( "dx.op.storeOutput" ) ).GroupBy( s => int.Parse( s.A[1] ) ).OrderBy( g => g.Key ) )
		{
			var t = new GenTarget { Row = g.Key, Name = g.Key < psFn.Out.Count ? $"{psFn.Out[g.Key].Name}{psFn.Out[g.Key].Index}" : "out" + g.Key };
			foreach ( var cg in g.GroupBy( s => int.Parse( s.A[3] ) ) ) { var last = cg.Last(); t.W[cg.Key] = ps.Opnd( last.A[4], last.AT[4] ); }
			targets.Add( t );
		}
		var discards = new List<ExprNode>();
		var discardIds = new List<int>();
		foreach ( var d in psFn.All.Where( i => i.Callee.StartsWith( "dx.op.discard" ) ) ) { discards.Add( ps.Opnd( d.A[1], d.AT[1] ) ); discardIds.Add( IsRef( d.A[1], out var did ) ? did : -1 ); }

		// vertex or domain stage of the same record: classify every interpolant component the pixel shader reads
		var vsOut = dsKey != 0 ? GenDsOut( c, dsKey, tw3Root, useDiskCache ) : GenVsOut( c, rec.Keys[0], tw3Root, useDiskCache );
		if ( dsKey != 0 ) res.Notes.Add( $"interpolants traced from domain shader {Hex( dsKey )} (ds_main)" );
		else if ( rec.Keys[0] == 0 ) res.Notes.Add( "record has no vertex shader key: every interpolant is unmapped" );

		var model = new ShaderModel
		{
			Graph = recs[0].Path, Tag = tag, PsKey = rec.Keys[1], VsKey = rec.Keys[0], DsKey = dsKey, Mode = gi.Mode, Params = gp, Nm = nm, Ps = psFn, PsTracer = ps,
			Targets = targets, Discards = discards, DiscardIds = discardIds, VsOut = vsOut,
		};

		// masked pass (tag 0x4023, the depth pre-pass with the material alpha test): traced so its discard conditions can be folded into this shader behind F_ALPHA_TEST
		var mrec = FindRecord( recs, 0x4023 );
		if ( mrec is not null )
		{
			try { model.Mask = GenTraceMask( c, gi, gp, mrec, tw3Root, useDiskCache ); }
			catch ( Exception ex ) { res.Notes.Add( "masked pass (0x4023) not traced: " + ex.Message ); }
		}
		else res.Notes.Add( "no record with tag 0x4023 and a pixel shader: no alpha-test discard to fold" );

		return model;
	}

	/// <summary>Generates s&amp;box <c>.shader</c> HLSL source purely in memory (thread-safe, no scratch/output files written).</summary>
	internal static (string? Hlsl, GenResult Result) GenerateShaderSource( ShaderMetaProbe.Cache c, BundleIndex index, string graphPath, uint tag, List<ShaderMetaProbe.Rec>? preindexedRecs = null, string? tw3Root = null )
	{
		var res = new GenResult { Graph = graphPath, TagHex = tag.ToString( "x" ), Slug = GenSlug( graphPath ) };
		try
		{
			var recs = preindexedRecs ?? c.Recs.Where( r => NormPath( r.Path ) == NormPath( graphPath ) ).ToList();
			var model = BuildModel( c, index, recs, tag, res, tw3Root, useDiskCache: false );
			if ( model is null ) return (null, res);

			var hlsl = GenEmitSource( model, index, res, out _, out _, out _, out _ );
			return (hlsl, res);
		}
		catch ( Exception ex )
		{
			res.Status = "failed";
			res.Error = ex.GetType().Name + ": " + ex.Message;
			return (null, res);
		}
	}

#if !TW3_MOUNT
	internal static GenResult GenerateShader( ShaderMetaProbe.Cache c, BundleIndex index, string graphPath, uint tag, string outDir )
	{
		var res = new GenResult { Graph = graphPath, TagHex = tag.ToString( "x" ), Slug = GenSlug( graphPath ) };
		try
		{
			var recs = c.Recs.Where( r => NormPath( r.Path ) == NormPath( graphPath ) ).ToList();
			genIndex = index;
			var model = BuildModel( c, index, recs, tag, res, tw3Root: null, useDiskCache: true );
			if ( model is null ) return res;

			GenEmit( model, res, outDir );
		}
		catch ( Exception ex )
		{
			res.Status = "failed";
			res.Error = ex.GetType().Name + ": " + ex.Message;
		}
		return res;
	}
#endif
}
