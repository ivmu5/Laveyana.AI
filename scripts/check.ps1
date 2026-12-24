$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    dotnet build Laveyana.AI.slnx --configuration Release
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $failedProjects = @()
    foreach ($project in (Get-ChildItem tests -Filter *.csproj -Recurse)) {
        dotnet run --configuration Release --no-build --project $project.FullName
        if ($LASTEXITCODE -ne 0) { $failedProjects += $project.Name }
    }

    if ($failedProjects.Count -gt 0) {
        Write-Error "Contract test failed: $($failedProjects -join ', ')"
        exit 1
    }
} finally {
    Pop-Location
}
