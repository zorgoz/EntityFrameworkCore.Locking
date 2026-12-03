$ErrorActionPreference = 'Stop'

$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$temporary = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$feed = Join-Path $temporary 'feed'
$consumer = Join-Path $temporary 'consumer'
$packageVersion = '1.0.0-consumer-test'

New-Item -ItemType Directory -Path $feed, $consumer -Force | Out-Null

try {
    foreach ($project in @('Common', 'Npgsql')) {
        $projectFile = Join-Path $root "$project\EntityFrameworkCore.Locking.$project.csproj"
        & dotnet pack $projectFile --nologo --no-restore "-p:PackageVersion=$packageVersion" -o $feed
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet pack failed for $project with exit code $LASTEXITCODE."
        }
    }

    @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="../feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local">
      <package pattern="EntityFrameworkCore.Locking.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
'@ | Set-Content -Path (Join-Path $consumer 'NuGet.config') -Encoding utf8

    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="EntityFrameworkCore.Locking.Npgsql" Version="$packageVersion" />
  </ItemGroup>
</Project>
"@ | Set-Content -Path (Join-Path $consumer 'Consumer.csproj') -Encoding utf8

    @'
#nullable enable
using System.Linq;
using EntityFrameworkCore.Locking.Npgsql.RowLock;
using Microsoft.EntityFrameworkCore;

public sealed class Parent
{
    public Owner? Owner { get; set; }
}

public sealed class Owner
{
}

public static class Consumer
{
    public static IQueryable<Parent> Query(DbSet<Parent> parents)
        => parents.IncludeReferenceWithRowLock(
            parent => parent.Owner,
            LockStrength.Share);
}
'@ | Set-Content -Path (Join-Path $consumer 'Consumer.cs') -Encoding utf8

    Push-Location $consumer
    try {
        $buildOutput = & dotnet build --nologo 2>&1
        $buildExitCode = $LASTEXITCODE
    }
    finally {
        Pop-Location
    }

    $buildOutput | ForEach-Object { Write-Host $_ }
    if ($buildExitCode -ne 0) {
        throw "Consumer build failed with exit code $buildExitCode."
    }

    if (($buildOutput -join "`n") -notmatch 'warning EFLK001') {
        throw 'The consumer build did not report the expected EFLK001 warning.'
    }

    Write-Host 'Analyzer package delivery verified: the consumer received warning EFLK001.'
}
finally {
    if (Test-Path $temporary) {
        Remove-Item -LiteralPath $temporary -Recurse -Force
    }
}
