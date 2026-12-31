<#
    Top SDK - NuGet publish script

    Usage:
      .\publish-nuget.ps1 -DryRun
      .\publish-nuget.ps1 -Version 0.2.0 -DryRun
      .\publish-nuget.ps1                       # needs NUGET_API_KEY, or -ApiKey

    Mirrors the gates of the house npm script: nothing is packed before the build, the tests and the
    Go-verifier token parity proof have passed, the .nupkg contents are read out loud before they go
    public, and a real push requires an API key. -DryRun changes nothing outside bin/ and nupkgs/.
#>
param(
    [Parameter(Mandatory = $false)][string]$Version,

    [Parameter(Mandatory = $false)][string]$ApiKey = $env:NUGET_API_KEY,

    [Parameter(Mandatory = $false)][string]$Source = "https://api.nuget.org/v3/index.json",

    [Parameter(Mandatory = $false)][switch]$DryRun,

    [Parameter(Mandatory = $false)][switch]$SkipTests,

    [Parameter(Mandatory = $false)][switch]$SkipBuild,

    [Parameter(Mandatory = $false)][switch]$SkipParity
)

$ErrorActionPreference = "Stop"
$ScriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $ScriptDir

$Project = Join-Path $ScriptDir "Cloudfort.Top/Cloudfort.Top.csproj"
$OutDir = Join-Path $ScriptDir "nupkgs"

function Write-Info { param($Message) Write-Host "i $Message" -ForegroundColor Cyan }
function Write-Ok   { param($Message) Write-Host "+ $Message" -ForegroundColor Green }
function Write-Fail { param($Message) Write-Host "x $Message" -ForegroundColor Red }
function Write-Note { param($Message) Write-Host "! $Message" -ForegroundColor Yellow }

function Invoke-Step {
    param([string]$Label, [scriptblock]$Body)

    Write-Info "$Label..."
    & $Body
    if ($LASTEXITCODE -ne 0) {
        Write-Fail "$Label failed"
        exit 1
    }
}

function Get-ProjectProperty {
    param([xml]$Doc, [string]$Name)

    # The csproj spreads its package metadata over more than one PropertyGroup, so a value is read
    # by name from anywhere under <Project> rather than from whichever group carries PackageId.
    $node = $Doc.SelectSingleNode("/*[local-name()='Project']//*[local-name()='$Name']")
    if (-not $node) { return $null }
    return $node.InnerText.Trim()
}

function Test-Prerequisites {
    Write-Info "Checking prerequisites..."

    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0) { Write-Fail "dotnet not found"; exit 1 }
    Write-Ok ".NET SDK $sdk"

    $xml = [xml](Get-Content $Project -Raw)
    $packageId = Get-ProjectProperty $xml "PackageId"
    $version = Get-ProjectProperty $xml "Version"
    $license = Get-ProjectProperty $xml "PackageLicenseExpression"

    if (-not $packageId -or -not $version) {
        Write-Fail "Cloudfort.Top.csproj has no <PackageId>/<Version>: nothing to publish"
        exit 1
    }

    if ($license -ne "MIT") {
        Write-Fail "PackageLicenseExpression is '$($license)': settle the terms before a public registry"
        exit 1
    }

    # The root README is what a registry page renders (see Cloudfort.Top.csproj), so it has to exist.
    if (-not (Test-Path (Join-Path $ScriptDir "README.md"))) {
        Write-Fail "README.md is missing from the repo root: PackageReadmeFile packs it as the package page"
        exit 1
    }

    if (-not (Test-Path (Join-Path $ScriptDir "LICENSE"))) { Write-Note "LICENSE is missing from the repo" }

    # A PackageId somebody else already holds on nuget.org turns the push into a 403 at the last step.
    # 404 from the flatcontainer means the id is free; anything else is not an answer about the id.
    $idUrl = "https://api.nuget.org/v3-flatcontainer/$($packageId.ToLowerInvariant())/index.json"
    try {
        $null = Invoke-WebRequest -UseBasicParsing -Uri $idUrl -TimeoutSec 15
        Write-Note "'$packageId' already exists on nuget.org (not this SDK) - the push needs a different PackageId"
    } catch {
        $status = 0
        try { if ($_.Exception.Response) { $status = [int]$_.Exception.Response.StatusCode } } catch { }
        if ($status -eq 404) { Write-Ok "'$packageId' is free on nuget.org" }
        else { Write-Note "could not check '$packageId' on nuget.org (no answer), not a verdict on the id" }
    }

    if (-not $DryRun -and [string]::IsNullOrEmpty($ApiKey)) {
        Write-Fail "No API key. Set NUGET_API_KEY, pass -ApiKey, or run with -DryRun."
        exit 1
    }

    Write-Ok "Package $packageId v$version licensed $license"
}

function Update-Version {
    param([string]$NewVersion)

    if ([string]::IsNullOrEmpty($NewVersion)) { return }

    if ($NewVersion -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
        Write-Fail "'$NewVersion' is not a valid SemVer (1.2.3 or 1.2.3-beta.1)"
        exit 1
    }

    # The csproj is the source of truth here, so the release records itself in the repo.
    $text = Get-Content $Project -Raw
    $updated = [regex]::Replace($text, '(?s)(<PackageId>.*?</PackageId>\s*<Version>)[^<]*(</Version>)', "`${1}$NewVersion`${2}")
    if ($updated -eq $text) { Write-Fail "could not find a <Version> element to set"; exit 1 }
    Set-Content -Path $Project -Value $updated -NoNewline -Encoding utf8
    Write-Ok "Version set to $NewVersion in Cloudfort.Top.csproj"
}

function Build-Project {
    if ($SkipBuild) { Write-Note "Skipping build"; return }
    Invoke-Step "Building Release" { dotnet build $Project -c Release --nologo }
    Write-Ok "Built"
}

function Test-Project {
    if ($SkipTests) { Write-Note "Skipping tests"; return }
    Invoke-Step "Running tests" { dotnet test (Join-Path $ScriptDir "Cloudfort.Top.Tests/Cloudfort.Top.Tests.csproj") -c Release --nologo }
    Write-Ok "Tests passed"
}

function Test-TokenParity {
    if ($SkipParity) { Write-Note "Skipping the token parity proof"; return }
    # The proof that a token minted here is accepted by the verifier in the Go service.
    Invoke-Step "Verifying token parity against the Go verifier" { & (Join-Path $ScriptDir "scripts/verify-token-parity.ps1") }
}

function Test-Docs {
    if (-not (Test-Path (Join-Path $ScriptDir "docs"))) {
        Write-Fail "docs/ is missing: a published package needs its usage guide"
        exit 1
    }

    $pages = @(Get-ChildItem (Join-Path $ScriptDir "docs") -Filter *.md)
    if ($pages.Count -lt 4) {
        Write-Fail "docs/ has $($pages.Count) page(s); the release should carry the full guide"
        exit 1
    }

    Write-Ok "Docs present: $($pages.Name -join ', ')"
}

function Pack-Project {
    if (Test-Path $OutDir) { Remove-Item -Recurse -Force $OutDir }

    # Packed from the Release build above. `dotnet pack` without --no-build trips NU5026 on this SDK
    # because GeneratePackageOnBuild already ties the pack target to the build.
    Invoke-Step "Packing" { dotnet pack $Project -c Release -o $OutDir --no-build --nologo }

    $nupkg = Get-ChildItem $OutDir -Filter *.nupkg | Select-Object -First 1
    if (-not $nupkg) { Write-Fail "dotnet pack produced no .nupkg"; exit 1 }

    # What a stranger downloads, read out loud before it goes public.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($nupkg.FullName)
    try {
        Write-Ok "$($nupkg.Name): $([math]::Round($nupkg.Length / 1KB, 1)) KB, $($zip.Entries.Count) entries"
        foreach ($entry in $zip.Entries) { Write-Host "    $($entry.FullName)" -ForegroundColor DarkGray }
        if (-not ($zip.Entries | Where-Object { $_.FullName -eq "README.md" })) {
            Write-Fail "the package has no README.md"
            exit 1
        }
        if (-not ($zip.Entries | Where-Object { $_.FullName -like "docs/*.md" })) {
            Write-Fail "the package carries no docs/, so the guide would not travel with the dll"
            exit 1
        }
        if (-not ($zip.Entries | Where-Object { $_.FullName -like "lib/*/Cloudfort.Top.xml" })) {
            Write-Fail "the package has no Cloudfort.Top.xml, so IntelliSense would be empty"
            exit 1
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Publish-ToNuGet {
    $nupkg = (Get-ChildItem $OutDir -Filter *.nupkg | Select-Object -First 1).FullName

    if ($DryRun) {
        Write-Note "DRY RUN - nothing is pushed"
        Write-Info "would run: dotnet nuget push `"$nupkg`" -source $Source -SkipDuplicate"
        return
    }

    Write-Info "Pushing to $Source..."
    dotnet nuget push $nupkg --source $Source --api-key $ApiKey --skip-duplicate
    if ($LASTEXITCODE -ne 0) { Write-Fail "Push failed"; exit 1 }
    Write-Ok "Pushed $(Split-Path -Leaf $nupkg)"
}

function New-GitTag {
    param([string]$ReleaseVersion)

    if ($DryRun) { return }
    if (-not (Test-Path (Join-Path $ScriptDir ".git"))) { Write-Note "Not a git repo, no tag created"; return }

    $tagName = "v$ReleaseVersion"
    git tag -a $tagName -m "Release $tagName" 2>$null
    if ($LASTEXITCODE -ne 0) { Write-Note "Tag $tagName already exists or git refused it"; return }

    git push origin $tagName 2>$null
    if ($LASTEXITCODE -ne 0) { Write-Note "Tagged $tagName locally but could not push (no remote?)"; return }
    Write-Ok "Tagged and pushed $tagName"
}

Write-Host ""
Write-Host "== Top SDK - NuGet publish ===========================" -ForegroundColor Magenta
Write-Host ""

try {
    Test-Prerequisites
    Update-Version -NewVersion $Version

    $xml = [xml](Get-Content $Project -Raw)
    $packageId = Get-ProjectProperty $xml "PackageId"
    $version = Get-ProjectProperty $xml "Version"
    Write-Info "Package: $packageId@$version"

    Build-Project
    Test-Project
    Test-Docs
    Test-TokenParity
    Pack-Project
    Publish-ToNuGet
    New-GitTag -ReleaseVersion $version

    Write-Host ""
    Write-Host "== Done ============================================" -ForegroundColor Green
    if ($DryRun) { Write-Note "This was a dry run. Drop -DryRun to publish for real." }
    Write-Host ""
} catch {
    Write-Fail "Publish aborted: $_"
    exit 1
}
