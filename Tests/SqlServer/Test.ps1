param([switch]$SyntaxOnly)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Tests.csproj'
dotnet test $project --filter 'Tier=Syntax' --nologo -v quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if ($SyntaxOnly) { exit 0 }

$assembly = Join-Path $PSScriptRoot 'bin\Debug\net10.0\EntityFrameworkCore.Locking.SqlServer.Tests.dll'
$previousGate = $env:EFLSS_SYNTAX_ASSEMBLY
try {
    $env:EFLSS_SYNTAX_ASSEMBLY = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
    dotnet test $project --no-build --no-restore --filter 'Tier=Engine' --nologo -v quiet --logger 'console;verbosity=detailed'
    $result = $LASTEXITCODE
}
finally {
    $env:EFLSS_SYNTAX_ASSEMBLY = $previousGate
}
exit $result
