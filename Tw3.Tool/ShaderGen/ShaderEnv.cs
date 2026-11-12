using System.Globalization;

/// Install paths, scratch directory and the big-stack runner shared by the shader tools.
internal static class ShaderEnv
{
	internal const string Bundles = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\bundles";

	internal const string Dxc = @"C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\dxc.exe";

	internal const string CachePath = @"D:\Games\Steam\steamapps\common\The Witcher 3\content\content0\shaderdx12_0.cache";

	internal static readonly string Scratch = Environment.GetEnvironmentVariable( "TW3_SCRATCH" ) ?? @"C:\Users\Rexami\AppData\Local\Temp\claude\C--Users-Rexami-Documents-s-box-projects-tw3-mount\6fc87ddf-0881-4285-903a-6b44c03efa73\scratchpad";

	internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	internal static int WithStack( Func<int> f )
	{
		int rc = 1; Exception? ex = null;
		var th = new Thread( () => { try { rc = f(); } catch ( Exception e ) { ex = e; } }, 768 * 1024 * 1024 );
		th.Start(); th.Join();
		if ( ex is not null ) { Console.WriteLine( "FAILED: " + ex ); return 1; }
		return rc;
	}
}
