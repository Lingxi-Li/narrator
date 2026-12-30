#Requires -Version 7.0

[CmdletBinding()]
param(
    [string]$DistDir,
    [string]$ConfigTemplatePath,
    [string]$OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression

$placeholderKey = 'YOUR_AZURE_SPEECH_KEY'

function Resolve-FullPath {
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }

    return [System.IO.Path]::GetFullPath((Join-Path (Get-Location).ProviderPath $Path))
}

function Resolve-CanonicalPath {
    param(
        [Parameter(Mandatory)]
        [string]$Path
    )

    $fullPath = Resolve-FullPath -Path $Path
    $root = [System.IO.Path]::GetPathRoot($fullPath)
    if ([string]::IsNullOrEmpty($root)) {
        return $fullPath
    }

    $remainder = $fullPath.Substring($root.Length)
    $segments = @($remainder -split '[\\/]+' | Where-Object { $_ -ne '' })
    $current = $root

    for ($i = 0; $i -lt $segments.Count; $i++) {
        $candidate = Join-Path $current $segments[$i]
        $isLast = $i -eq ($segments.Count - 1)

        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $dirInfo = [System.IO.DirectoryInfo]::new($candidate)
            $target = $dirInfo.ResolveLinkTarget($true)
            $current = if ($null -ne $target) { $target.FullName } else { $dirInfo.FullName }
        }
        elseif ($isLast -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            $fileInfo = [System.IO.FileInfo]::new($candidate)
            $target = $fileInfo.ResolveLinkTarget($true)
            $current = if ($null -ne $target) { $target.FullName } else { $fileInfo.FullName }
        }
        else {
            $current = $candidate
        }
    }

    return [System.IO.Path]::GetFullPath($current)
}

function Test-PathUnderDirectory {
    param(
        [Parameter(Mandatory)]
        [string]$CandidatePath,

        [Parameter(Mandatory)]
        [string]$DirectoryPath
    )

    $prefix = $DirectoryPath.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    return $CandidatePath.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
}

function Test-ExcludedArchivePath {
    param(
        [Parameter(Mandatory)]
        [string]$RelativePath
    )

    $normalized = $RelativePath -replace '\\', '/'
    $fileName = [System.IO.Path]::GetFileName($normalized)
    return $normalized -ieq 'config.json' `
        -or $fileName -ieq 'config.json' `
        -or $fileName -ieq 'config.example.json' `
        -or $fileName -like '*.pdb' `
        -or $fileName -like '*.log' `
        -or $fileName -like 'narrator.log*'
}

function Test-PlaceholderConfig {
    param(
        [Parameter(Mandatory)]
        [object]$Config,

        [Parameter(Mandatory)]
        [string]$SourceLabel
    )

    $azureSpeechProp = $Config.PSObject.Properties['azureSpeech']
    if ($null -eq $azureSpeechProp -or $null -eq $azureSpeechProp.Value) {
        throw "$SourceLabel is missing the 'azureSpeech' section."
    }

    $allowedAzureSpeechFields = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$allowedAzureSpeechFields.Add('region')
    [void]$allowedAzureSpeechFields.Add('voiceName')
    [void]$allowedAzureSpeechFields.Add('resources')

    foreach ($prop in $azureSpeechProp.Value.PSObject.Properties) {
        if (-not $allowedAzureSpeechFields.Contains($prop.Name)) {
            $propName = $prop.Name
            throw "$SourceLabel contains unsupported 'azureSpeech.$propName' property."
        }
    }

    $resourcesProp = $azureSpeechProp.Value.PSObject.Properties['resources']
    if ($null -eq $resourcesProp -or $null -eq $resourcesProp.Value) {
        throw "$SourceLabel is missing 'azureSpeech.resources'."
    }

    $resources = @($resourcesProp.Value)
    if ($resources.Count -eq 0) {
        throw "$SourceLabel must define at least one entry in 'azureSpeech.resources'."
    }

    $allowedResourceFields = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$allowedResourceFields.Add('name')
    [void]$allowedResourceFields.Add('key')
    [void]$allowedResourceFields.Add('region')

    for ($i = 0; $i -lt $resources.Count; $i++) {
        $resource = $resources[$i]
        $nameProp = $resource.PSObject.Properties['name']
        $resourceName = if ($null -ne $nameProp -and -not [string]::IsNullOrWhiteSpace([string]$nameProp.Value)) {
            [string]$nameProp.Value
        }
        else {
            "resources[$i]"
        }

        foreach ($prop in $resource.PSObject.Properties) {
            if (-not $allowedResourceFields.Contains($prop.Name)) {
                $propName = $prop.Name
                throw "$SourceLabel resource '$resourceName' contains unsupported property '$propName'."
            }
        }

        $keyProp = $resource.PSObject.Properties['key']
        $keyValue = if ($null -ne $keyProp) { [string]$keyProp.Value } else { '' }
        if ($keyValue -cne $placeholderKey) {
            throw "$SourceLabel resource '$resourceName' must use placeholder key '$placeholderKey'."
        }
    }
}

function Get-MinimalRuntimeFiles {
    param(
        [Parameter(Mandatory)]
        [string]$CanonicalDistDir,

        [Parameter(Mandatory)]
        [string]$CanonicalLiveConfigPath
    )

    $depsPath = Join-Path $CanonicalDistDir 'Narrator.deps.json'
    $runtimeConfigPath = Join-Path $CanonicalDistDir 'Narrator.runtimeconfig.json'

    if (-not (Test-Path -LiteralPath $depsPath -PathType Leaf)) {
        throw "Required file not found: $depsPath"
    }

    if (-not (Test-Path -LiteralPath $runtimeConfigPath -PathType Leaf)) {
        throw "Required file not found: $runtimeConfigPath"
    }

    $runtimeConfig = (Get-Content -LiteralPath $runtimeConfigPath -Raw -Encoding UTF8) | ConvertFrom-Json
    $runtimeOptionsProp = $runtimeConfig.PSObject.Properties['runtimeOptions']
    if ($null -eq $runtimeOptionsProp -or $null -eq $runtimeOptionsProp.Value) {
        throw "Invalid runtimeconfig (missing 'runtimeOptions'): $runtimeConfigPath"
    }

    $runtimeOptions = $runtimeOptionsProp.Value
    if ($null -ne $runtimeOptions.PSObject.Properties['frameworks'] -or $null -ne $runtimeOptions.PSObject.Properties['framework']) {
        throw "Expected a self-contained publish in '$CanonicalDistDir', but a framework-dependent target framework declaration was found in Narrator.runtimeconfig.json."
    }

    $includedFrameworksProp = $runtimeOptions.PSObject.Properties['includedFrameworks']
    if ($null -eq $includedFrameworksProp -or -not ($includedFrameworksProp.Value -is [System.Array]) -or $includedFrameworksProp.Value.Length -eq 0) {
        throw "Expected a self-contained publish in '$CanonicalDistDir', but no 'includedFrameworks' declaration was found in Narrator.runtimeconfig.json."
    }

    $deps = (Get-Content -LiteralPath $depsPath -Raw -Encoding UTF8) | ConvertFrom-Json
    $runtimeTargetProp = $deps.PSObject.Properties['runtimeTarget']
    if ($null -eq $runtimeTargetProp -or $null -eq $runtimeTargetProp.Value) {
        throw "Invalid deps file (missing 'runtimeTarget'): $depsPath"
    }

    $targetName = [string]$runtimeTargetProp.Value.name
    if ([string]::IsNullOrWhiteSpace($targetName) -or $targetName -notlike '*/win-x64') {
        throw "Expected a win-x64 publish in '$CanonicalDistDir', but Narrator.deps.json targets '$targetName'."
    }

    $targetsProp = $deps.PSObject.Properties['targets']
    $targetSectionProp = if ($null -ne $targetsProp -and $null -ne $targetsProp.Value) {
        $targetsProp.Value.PSObject.Properties[$targetName]
    }
    else {
        $null
    }

    if ($null -eq $targetSectionProp -or $null -eq $targetSectionProp.Value) {
        throw "Target section '$targetName' not found in $depsPath."
    }

    $relativeFiles = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$relativeFiles.Add('Narrator.exe')
    [void]$relativeFiles.Add('Narrator.deps.json')
    [void]$relativeFiles.Add('Narrator.runtimeconfig.json')

    foreach ($libraryProp in $targetSectionProp.Value.PSObject.Properties) {
        $library = $libraryProp.Value
        if ($null -eq $library) {
            continue
        }

        foreach ($sectionName in @('runtime', 'native')) {
            $sectionProp = $library.PSObject.Properties[$sectionName]
            if ($null -eq $sectionProp -or $null -eq $sectionProp.Value) {
                continue
            }

            foreach ($assetProp in $sectionProp.Value.PSObject.Properties) {
                $fileName = [System.IO.Path]::GetFileName($assetProp.Name)
                if ([string]::IsNullOrWhiteSpace($fileName) -or $fileName -eq '_._') {
                    continue
                }

                [void]$relativeFiles.Add($fileName)
            }
        }

        $resourcesProp = $library.PSObject.Properties['resources']
        if ($null -ne $resourcesProp -and $null -ne $resourcesProp.Value) {
            foreach ($resourceAssetProp in $resourcesProp.Value.PSObject.Properties) {
                $fileName = [System.IO.Path]::GetFileName($resourceAssetProp.Name)
                if ([string]::IsNullOrWhiteSpace($fileName) -or $fileName -eq '_._') {
                    continue
                }

                $localeProp = $resourceAssetProp.Value.PSObject.Properties['locale']
                $locale = if ($null -ne $localeProp) { [string]$localeProp.Value } else { '' }
                if (-not [string]::IsNullOrWhiteSpace($locale)) {
                    if ($locale -notmatch '^[A-Za-z0-9-]+$') {
                        throw "Invalid resource locale '$locale' in Narrator.deps.json."
                    }

                    $relativePath = "$locale/$fileName"
                }
                else {
                    $relativePath = $fileName
                }

                [void]$relativeFiles.Add($relativePath)
            }
        }
    }

    foreach ($requiredHostFile in @('hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll')) {
        if (-not $relativeFiles.Contains($requiredHostFile)) {
            throw "Expected a self-contained publish in '$CanonicalDistDir', but '$requiredHostFile' was not declared in Narrator.deps.json."
        }
    }

    $orderedFiles = @($relativeFiles | Sort-Object)
    $missingFiles = [System.Collections.Generic.List[string]]::new()

    foreach ($relativePath in $orderedFiles) {
        if (Test-ExcludedArchivePath -RelativePath $relativePath) {
            throw "Runtime asset list unexpectedly contains excluded file '$relativePath'."
        }

        $candidatePath = Join-Path $CanonicalDistDir ($relativePath -replace '/', '\')
        if (-not (Test-Path -LiteralPath $candidatePath -PathType Leaf)) {
            $missingFiles.Add($relativePath)
            continue
        }

        $canonicalCandidate = Resolve-CanonicalPath -Path $candidatePath
        if (-not (Test-PathUnderDirectory -CandidatePath $canonicalCandidate -DirectoryPath $CanonicalDistDir)) {
            throw "Runtime file '$relativePath' resolves outside '$CanonicalDistDir' ('$canonicalCandidate')."
        }

        if ([string]::Equals($canonicalCandidate, $CanonicalLiveConfigPath, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Runtime file '$relativePath' resolves to live config '$CanonicalLiveConfigPath'."
        }
    }

    if ($missingFiles.Count -gt 0) {
        throw ('Missing required runtime file(s) in ''{0}'': {1}' -f $CanonicalDistDir, ($missingFiles -join ', '))
    }

    return $orderedFiles
}

function Add-FileToZip {
    param(
        [Parameter(Mandatory)]
        [System.IO.Compression.ZipArchive]$Archive,

        [Parameter(Mandatory)]
        [string]$SourcePath,

        [Parameter(Mandatory)]
        [string]$EntryName
    )

    # Open with ReadWrite + Delete share so packaging succeeds while dist\Narrator.exe is running.
    $shareMode = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
    $sourceStream = [System.IO.FileStream]::new(
        $SourcePath,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::Read,
        $shareMode)

    try {
        $entry = $Archive.CreateEntry($EntryName, [System.IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = [System.IO.File]::GetLastWriteTime($SourcePath)
        $entryStream = $entry.Open()
        try {
            $sourceStream.CopyTo($entryStream)
        }
        finally {
            $entryStream.Dispose()
        }
    }
    finally {
        $sourceStream.Dispose()
    }
}

function Test-PackagedZip {
    param(
        [Parameter(Mandatory)]
        [string]$ZipPath,

        [Parameter(Mandatory)]
        [string[]]$ExpectedRuntimeFiles,

        [Parameter(Mandatory)]
        [byte[]]$ExpectedTemplateBytes
    )

    $expectedSet = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $ExpectedRuntimeFiles) {
        [void]$expectedSet.Add($file)
    }

    [void]$expectedSet.Add('config.json')

    $zipStream = [System.IO.FileStream]::new($ZipPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($zipStream, [System.IO.Compression.ZipArchiveMode]::Read, $false)
        try {
            $actualNames = @($archive.Entries | ForEach-Object { $_.FullName })
            if ($actualNames.Count -ne $expectedSet.Count) {
                throw ('Zip entry count mismatch: expected {0}, found {1}.' -f $expectedSet.Count, $actualNames.Count)
            }

            foreach ($name in $actualNames) {
                if ($name -ine 'config.json' -and (Test-ExcludedArchivePath -RelativePath $name)) {
                    throw "Unexpected excluded file found in archive: $name"
                }

                if (-not $expectedSet.Contains($name)) {
                    throw "Unexpected file found in archive: $name"
                }
            }

            $configEntry = $archive.GetEntry('config.json')
            if ($null -eq $configEntry) {
                throw 'Packaged archive is missing ''config.json''.'
            }

            $entryStream = $configEntry.Open()
            $memoryStream = [System.IO.MemoryStream]::new()
            try {
                $entryStream.CopyTo($memoryStream)
                $packagedBytes = $memoryStream.ToArray()
            }
            finally {
                $memoryStream.Dispose()
                $entryStream.Dispose()
            }

            $bytesMatch = $packagedBytes.Length -eq $ExpectedTemplateBytes.Length
            if ($bytesMatch) {
                for ($i = 0; $i -lt $packagedBytes.Length; $i++) {
                    if ($packagedBytes[$i] -ne $ExpectedTemplateBytes[$i]) {
                        $bytesMatch = $false
                        break
                    }
                }
            }

            if (-not $bytesMatch) {
                throw 'Packaged ''config.json'' bytes do not match the template config file.'
            }

            $packagedText = [System.Text.Encoding]::UTF8.GetString($packagedBytes).TrimStart([char]0xFEFF)
            $packagedConfig = $packagedText | ConvertFrom-Json
            Test-PlaceholderConfig -Config $packagedConfig -SourceLabel 'Packaged config.json'
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $zipStream.Dispose()
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($DistDir)) {
    $DistDir = Join-Path $repoRoot 'dist'
}

if ([string]::IsNullOrWhiteSpace($ConfigTemplatePath)) {
    $ConfigTemplatePath = Join-Path $repoRoot 'src\Narrator.App\config.example.json'
}

if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $repoRoot 'release\Narrator-win-x64.zip'
}

$resolvedDistDir = Resolve-FullPath -Path $DistDir
$resolvedTemplatePath = Resolve-FullPath -Path $ConfigTemplatePath
$resolvedOutputPath = Resolve-FullPath -Path $OutputPath

if (-not (Test-Path -LiteralPath $resolvedDistDir -PathType Container)) {
    throw "Dist directory not found: $resolvedDistDir"
}

if (-not (Test-Path -LiteralPath $resolvedTemplatePath -PathType Leaf)) {
    throw "Config template file not found: $resolvedTemplatePath"
}

$canonicalDistDir = Resolve-CanonicalPath -Path $resolvedDistDir
$canonicalTemplatePath = Resolve-CanonicalPath -Path $resolvedTemplatePath
$canonicalOutputPath = Resolve-CanonicalPath -Path $resolvedOutputPath
$canonicalLiveConfigPath = Resolve-CanonicalPath -Path (Join-Path $canonicalDistDir 'config.json')

if ([string]::Equals($canonicalTemplatePath, $canonicalLiveConfigPath, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to use live config file '$canonicalLiveConfigPath' as the package config template."
}

if ([string]::Equals($canonicalOutputPath, $canonicalTemplatePath, [System.StringComparison]::OrdinalIgnoreCase) `
    -or [string]::Equals($canonicalOutputPath, $canonicalDistDir, [System.StringComparison]::OrdinalIgnoreCase) `
    -or (Test-PathUnderDirectory -CandidatePath $canonicalOutputPath -DirectoryPath $canonicalDistDir) `
    -or (Test-PathUnderDirectory -CandidatePath $resolvedOutputPath -DirectoryPath $resolvedDistDir)) {
    throw "Refusing to write archive to '$resolvedOutputPath' because it overlaps an input path."
}

$templateBytes = [System.IO.File]::ReadAllBytes($canonicalTemplatePath)
$templateText = [System.Text.Encoding]::UTF8.GetString($templateBytes).TrimStart([char]0xFEFF)
$templateConfig = $templateText | ConvertFrom-Json
Test-PlaceholderConfig -Config $templateConfig -SourceLabel $canonicalTemplatePath

$runtimeFiles = @(Get-MinimalRuntimeFiles -CanonicalDistDir $canonicalDistDir -CanonicalLiveConfigPath $canonicalLiveConfigPath)

$outputDir = Split-Path -Parent $resolvedOutputPath
if (-not [string]::IsNullOrWhiteSpace($outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}

$tempZipName = '{0}.{1}.tmp' -f [System.IO.Path]::GetFileName($resolvedOutputPath), [Guid]::NewGuid().ToString('N')
$tempZipPath = Join-Path $outputDir $tempZipName

try {
    $zipStream = [System.IO.FileStream]::new(
        $tempZipPath,
        [System.IO.FileMode]::CreateNew,
        [System.IO.FileAccess]::ReadWrite,
        [System.IO.FileShare]::None)
    try {
        $archive = [System.IO.Compression.ZipArchive]::new($zipStream, [System.IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            foreach ($relativePath in $runtimeFiles) {
                $sourcePath = Join-Path $canonicalDistDir ($relativePath -replace '/', '\')
                Add-FileToZip -Archive $archive -SourcePath $sourcePath -EntryName $relativePath
            }

            Add-FileToZip -Archive $archive -SourcePath $canonicalTemplatePath -EntryName 'config.json'
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $zipStream.Dispose()
    }

    Test-PackagedZip -ZipPath $tempZipPath -ExpectedRuntimeFiles $runtimeFiles -ExpectedTemplateBytes $templateBytes

    Move-Item -LiteralPath $tempZipPath -Destination $resolvedOutputPath -Force
}
finally {
    if (Test-Path -LiteralPath $tempZipPath -PathType Leaf) {
        Remove-Item -LiteralPath $tempZipPath -Force -ErrorAction SilentlyContinue
    }
}

$outputFile = Get-Item -LiteralPath $resolvedOutputPath
$totalFiles = $runtimeFiles.Count + 1
$sizeMb = $outputFile.Length / 1MB
Write-Output ('Packaged {0} files ({1:N2} MB) -> {2}' -f $totalFiles, $sizeMb, $resolvedOutputPath)
