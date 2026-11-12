/// <summary>
/// Entry points for the shader generator (see docs/SHADERGEN.md). The implementation is in ShaderGenCommands / ShaderGenerator (this folder).
/// shader-gen &lt;graph&gt; &lt;tagHex&gt; [outDir]: one graph + tag. shader-gen --selftest &lt;expr_json dir&gt; [--record]: the regression gate (ShaderGenSelfTest; also reachable as shader-gen-selftest once Program.cs dispatches it). shader-gen-sweep [outDir] [graph substring...]: every blended graph a mesh imports.
/// </summary>
static class ShaderGenCommand
{
	public static int Run( string[] args ) => args.Length > 1 && args[1] == "--selftest"
		? ShaderGenSelfTest.Run( args.Skip( 1 ).ToArray() )
		: args.Length < 3
		? Usage()
		: ShaderGenCommands.GenRun( args[1], args[2], args.Length > 3 ? args[3] : null );

	public static int Sweep( string[] args ) => ShaderGenCommands.GenSweep( args.Length > 1 ? args[1] : null, args.Skip( 2 ).ToArray() );

	static int Usage()
	{
		Console.WriteLine( "usage: shader-gen <graph path or unique substring> <tagHex> [outDir]   (default outDir: <TW3_SCRATCH>\\shadergen)" );
		return 1;
	}
}
