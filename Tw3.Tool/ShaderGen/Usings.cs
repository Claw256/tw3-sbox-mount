// Shared static imports for the shader generator modules, so module code can call its siblings' helpers unqualified (the code was moved out of one probe class).
global using static ShaderEnv;
global using static DxilReader;
global using static IrSemantics;
global using static Interpreter;
global using static ExprText;
global using static ShaderGraphCatalog;
global using static GenNaming;
global using static Interpolants;
global using static ExprGraph;
global using static ShaderTextWriter;
global using static ShaderGenerator;
global using static ShaderGenCommands;
global using static SelfCheck;
global using static ExprApproximation;
