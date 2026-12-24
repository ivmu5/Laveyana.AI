$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    dotnet build Laveyana.AI.slnx --configuration Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Get-ChildItem tests -Filter *.csproj -Recurse | ForEach-Object {
        dotnet run --configuration Release --no-build --project $_.FullName
        if ($LASTEXITCODE -ne 0) { throw "Contract test failed: $($_.Name)" }
    }
} finally {
    Pop-Location
}
