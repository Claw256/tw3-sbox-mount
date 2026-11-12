<#
.SYNOPSIS
Rebuilds Tw3.Tool and regenerates the shipped generated-shader set and its registry (docs\SHADERGEN.md, "Reproducing the shipped set").

.DESCRIPTION
Runs, in order, the documented commands:
  1. dotnet build Tw3.Tool (Release)                       skipped with -SkipBuild
  2. Tw3.Tool shader-gen-worklist <scratch>\worklist        every (graph, tag) pair of the material uses
  3. Tw3.Tool shader-gen <graph> <tag> <out>\all            once per wave-1 colour row that has a pixel shader
     (wave 1 = pbr_std / tint_mask opaque graphs and all blended and additive graphs; 0x4023 is folded in)
  4. Tw3.Tool shader-gen-verify-all <out>\all               the numeric gate (1e-5); failing shaders are not shipped
  5. Tw3.Tool shader-gen-registry <out>\shaders <out>\shaders   the registry the mount reads (no 'all')

The Witcher 3 install (bundles, texture cache) is read in place. Nothing is written into the repo except the
Tw3.Tool build output (Tw3.Tool\bin, Tw3.Tool\obj), so run it from a private copy of the repo if an agent may be using the tree.
Game data never goes into the repo: the output and the scratch folder are the only places written.

.PARAMETER OutDir
Output folder (created). Layout:
  all\            every generated .shader and .expr.json (gate passing or not)
  shaders\        the shipped set: gate-passing .shader files + tw3_gen_registry.txt
  failed_gate\    .shader files that failed the gate (not shipped, not in the registry)
  logs\           commands.txt (every command line run) and one log per step
  compare.tsv     only with -Compare

.PARAMETER Scratch
TW3_SCRATCH for the tool (dxc disassembly cache). Default: %TEMP%\tw3_shadergen.

.PARAMETER Compare
Folder of previously shipped shaders (for example the mount's Assets\shaders). Writes compare.tsv: each shader and the
registry as same / differs / new / missing, with the number of differing lines.

.PARAMETER SkipBuild
Do not build Tw3.Tool first (use the existing Release build).

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File tools\regen-shaders.ps1 -OutDir %TEMP%\tw3_regen\out -Compare "D:\Games\Steam\steamapps\common\sbox\mount\witcher3\Assets\shaders"
#>
param(
	[Parameter( Mandatory = $true )] [string] $OutDir,
	[string] $Scratch = '',
	[string] $Compare = '',
	[switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'Tw3.Tool\Tw3.Tool.csproj'
$tool = Join-Path $root 'Tw3.Tool\bin\Release\net10.0\Tw3.Tool.dll'

if ( $Scratch -eq '' ) { $Scratch = Join-Path $env:TEMP 'tw3_shadergen' }
$OutDir = [IO.Path]::GetFullPath( $OutDir )
$Scratch = [IO.Path]::GetFullPath( $Scratch )
$all = Join-Path $OutDir 'all'
$shaders = Join-Path $OutDir 'shaders'
$failed = Join-Path $OutDir 'failed_gate'
$logs = Join-Path $OutDir 'logs'
foreach ( $d in @( $all, $shaders, $failed, $logs, $Scratch ) ) { New-Item -ItemType Directory -Force -Path $d | Out-Null }

$commands = Join-Path $logs 'commands.txt'
$env:TW3_SCRATCH = $Scratch

# Runs one command line and writes its output to logs\<logName>. Stops on a non-zero exit code unless -AllowExit is given.
function Invoke-Step( [string] $display, [scriptblock] $run, [string] $logName, [bool] $append, [bool] $allowExit )
{
	Add-Content -Path $commands -Value $display -Encoding ASCII
	$log = Join-Path $logs $logName
	Push-Location $root
	try
	{
		if ( $append ) { & $run | Out-File -FilePath $log -Encoding utf8 -Append }
		else { & $run | Out-File -FilePath $log -Encoding utf8 }
	}
	finally { Pop-Location }
	if ( $LASTEXITCODE -ne 0 -and -not $allowExit ) { throw "step failed (exit $LASTEXITCODE): $display (see $log)" }
	return $LASTEXITCODE
}

Set-Content -Path $commands -Value "# regen-shaders.ps1 run $( Get-Date -Format 's' ) in $root" -Encoding ASCII

# 1. Build Tw3.Tool
if ( -not $SkipBuild )
{
	$display = "dotnet build `"$project`" -c Release"
	Invoke-Step $display { dotnet build $project -c Release } 'build.log' $false $false | Out-Null
}
if ( -not ( Test-Path $tool ) ) { throw "Tw3.Tool not built: $tool" }
$toolCmd = "dotnet `"$tool`""

# 2. Worklist: the (graph, tag) pairs and their wave
$worklistDir = Join-Path $Scratch 'worklist'
Invoke-Step "$toolCmd shader-gen-worklist `"$worklistDir`"" { dotnet $tool shader-gen-worklist $worklistDir } 'worklist.log' $false $false | Out-Null
$worklist = Join-Path $worklistDir 'shader_gen_worklist.tsv'
$rows = @( Import-Csv -Path $worklist -Delimiter "`t" | Where-Object { $_.role -eq 'colour' -and $_.wave -eq '1' -and $_.available -eq 'yes' } )
Write-Host "wave-1 colour rows with a pixel shader: $( $rows.Count )"

# 3. Generate every wave-1 colour shader (the 0x4023 alpha test is folded into each one)
Remove-Item -Path ( Join-Path $all '*' ) -Force -ErrorAction SilentlyContinue
$n = 0
foreach ( $r in $rows )
{
	$n++
	$display = "$toolCmd shader-gen `"$( $r.graph )`" $( $r.tag ) `"$all`""
	Invoke-Step $display { dotnet $tool shader-gen $r.graph $r.tag $all } 'shader-gen.log' $true $false | Out-Null
	Write-Host "[$n/$( $rows.Count )] $( $r.shader )"
}

# 4. Numeric gate: a shader ships only if its expression matches the IR interpreter (max rel err 1e-5)
$verifyLog = Join-Path $logs 'verify-all.log'
Invoke-Step "$toolCmd shader-gen-verify-all `"$all`"" { dotnet $tool shader-gen-verify-all $all } 'verify-all.log' $false $true | Out-Null
$failedNames = @{}
$current = ''
foreach ( $line in Get-Content -Path $verifyLog )
{
	if ( $line -match '^(tw3_gen_\S+\.expr\.json)$' ) { $current = $matches[1]; continue }
	if ( $line -match '^FAIL (tw3_gen_\S+\.expr\.json):' ) { $failedNames[ $matches[1] -replace '\.expr\.json$', '' ] = $true; continue }
	if ( $line -like 'FAIL *' -and $current -ne '' ) { $failedNames[ $current -replace '\.expr\.json$', '' ] = $true }
}
$summary = Get-Content -Path $verifyLog | Where-Object { $_ -like 'shader-gen-verify-all:*' }
Write-Host $summary

Remove-Item -Path ( Join-Path $shaders '*' ) -Force -ErrorAction SilentlyContinue
Remove-Item -Path ( Join-Path $failed '*' ) -Force -ErrorAction SilentlyContinue
$passCount = 0
$failCount = 0
foreach ( $f in Get-ChildItem -Path $all -Filter 'tw3_gen_*.shader' )
{
	if ( $failedNames.ContainsKey( $f.BaseName ) ) { Copy-Item -Path $f.FullName -Destination $failed; $failCount++ }
	else { Copy-Item -Path $f.FullName -Destination $shaders; $passCount++ }
}
Write-Host "shipped shaders: $passCount, failed gate (not shipped): $failCount"
foreach ( $k in $failedNames.Keys ) { Write-Host "  gate failure: $k" }

# 5. Registry the mount reads (only shaders present in the shipped folder; no 'all')
Invoke-Step "$toolCmd shader-gen-registry `"$shaders`" `"$shaders`"" { dotnet $tool shader-gen-registry $shaders $shaders } 'registry.log' $false $false | Out-Null
$registry = Join-Path $shaders 'tw3_gen_registry.txt'
Write-Host "registry: $( ( Get-Content $registry | Where-Object { -not $_.StartsWith( '#' ) } ).Count ) lines"

# Optional: compare with a shipped folder
if ( $Compare -ne '' )
{
	$cmp = [IO.Path]::GetFullPath( $Compare )
	$names = @( ( Get-ChildItem -Path $shaders -Filter '*.shader' ).Name ) + @( ( Get-ChildItem -Path $cmp -Filter 'tw3_gen_*.shader' ).Name ) | Sort-Object -Unique
	$lines = New-Object System.Collections.Generic.List[string]
	$lines.Add( "name`tstatus`tdiffering_lines" )
	foreach ( $name in $names )
	{
		$a = Join-Path $shaders $name
		$b = Join-Path $cmp $name
		$ha = Test-Path $a
		$hb = Test-Path $b
		if ( $ha -and -not $hb ) { $lines.Add( "$name`tnew`t-" ); continue }
		if ( $hb -and -not $ha ) { $lines.Add( "$name`tmissing`t-" ); continue }
		if ( ( Get-FileHash $a ).Hash -eq ( Get-FileHash $b ).Hash ) { $lines.Add( "$name`tsame`t0" ); continue }
		$diff = @( Compare-Object ( Get-Content $a ) ( Get-Content $b ) ).Count
		$lines.Add( "$name`tdiffers`t$diff" )
	}
	$regB = Join-Path $cmp 'tw3_gen_registry.txt'
	if ( ( Test-Path $regB ) -and ( ( Get-FileHash $registry ).Hash -ne ( Get-FileHash $regB ).Hash ) ) { $lines.Add( "tw3_gen_registry.txt`tdiffers`t-" ) }
	else { $lines.Add( "tw3_gen_registry.txt`tsame-or-missing`t-" ) }
	Set-Content -Path ( Join-Path $OutDir 'compare.tsv' ) -Value $lines -Encoding utf8
	$counts = $lines | Select-Object -Skip 1 | ForEach-Object { ( $_ -split "`t" )[1] } | Group-Object | ForEach-Object { "$( $_.Name )=$( $_.Count )" }
	Write-Host "compare with ${cmp}: $( $counts -join ', ' ) (see compare.tsv)"
}

Write-Host "done: $OutDir"
