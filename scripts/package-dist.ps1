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

function Read-BundleEntryText {
    param(
        [Parameter(Mandatory)]
        [byte[]]$ExeBytes,

        [Parameter(Mandatory)]
        [pscustomobject]$Entry,

        [Parameter(Mandatory)]
        [string]$EntryLabel
    )

    [long]$offset = $Entry.Offset
    [long]$size = $Entry.Size
    [long]$compressedSize = $Entry.CompressedSize

    if ($compressedSize -ne 0) {
        throw "Single-file bundle entry '$EntryLabel' is unexpectedly compressed (compressedSize=$compressedSize)."
    }

    if ($offset -lt 0 -or $size -le 0 -or $offset -gt $ExeBytes.LongLength -or $size -gt ($ExeBytes.LongLength - $offset)) {
        throw "Invalid single-file bundle range for '$EntryLabel'."
    }

    if ($offset -gt [int]::MaxValue -or $size -gt [int]::MaxValue) {
        throw "Single-file bundle entry '$EntryLabel' exceeds supported in-memory bounds."
    }

    $entryBytes = [byte[]]::new([int]$size)
    [System.Buffer]::BlockCopy($ExeBytes, [int]$offset, $entryBytes, 0, [int]$size)
    return [System.Text.Encoding]::UTF8.GetString($entryBytes).TrimStart([char]0xFEFF)
}

function Read-SingleFileBundleMetadata {
    param(
        [Parameter(Mandatory)]
        [string]$ExePath,

        [Parameter(Mandatory)]
        [string]$CanonicalDistDir
    )

    # Open with ReadWrite + Delete share so packaging succeeds while dist\Narrator.exe is running.
    $shareMode = [System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete
    $fileStream = [System.IO.FileStream]::new(
        $ExePath,
        [System.IO.FileMode]::Open,
        [System.IO.FileAccess]::Read,
        $shareMode)
    $copyStream = [System.IO.MemoryStream]::new()
    try {
        $fileStream.CopyTo($copyStream)
        $exeBytes = $copyStream.ToArray()
    }
    finally {
        $copyStream.Dispose()
        $fileStream.Dispose()
    }

    # Official .NET single-file bundle signature (32 bytes, immediately preceded by Int64 header offset).
    $bundleSignature = [byte[]]@(
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
        0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
        0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae
    )

    $searchStart = 8
    $maxSearchStart = $exeBytes.Length - $bundleSignature.Length

    while ($searchStart -le $maxSearchStart) {
        $pos = [System.Array]::IndexOf($exeBytes, $bundleSignature[0], $searchStart)
        if ($pos -lt 0 -or $pos -gt $maxSearchStart) {
            break
        }

        $matched = $true
        for ($i = 1; $i -lt $bundleSignature.Length; $i++) {
            if ($exeBytes[$pos + $i] -ne $bundleSignature[$i]) {
                $matched = $false
                break
            }
        }

        if (-not $matched) {
            $searchStart = $pos + 1
            continue
        }

        $headerOffset = [System.BitConverter]::ToInt64($exeBytes, $pos - 8)
        if ($headerOffset -le 0 -or $headerOffset -ge $exeBytes.LongLength) {
            $searchStart = $pos + 1
            continue
        }

        $ms = [System.IO.MemoryStream]::new($exeBytes, $false)
        $br = [System.IO.BinaryReader]::new($ms, [System.Text.Encoding]::UTF8, $true)
        try {
            $ms.Position = $headerOffset
            $majorVersion = $br.ReadUInt32()
            $minorVersion = $br.ReadUInt32()
            $fileCount = $br.ReadInt32()

            if ($majorVersion -lt 2 -or $majorVersion -gt 6 -or $minorVersion -ne 0 -or $fileCount -le 0) {
                $searchStart = $pos + 1
                continue
            }

            [void]$br.ReadString() # bundleId
            $headerDepsOffset = $br.ReadInt64()
            $headerDepsSize = $br.ReadInt64()
            $headerRuntimeConfigOffset = $br.ReadInt64()
            $headerRuntimeConfigSize = $br.ReadInt64()
            $flags = $br.ReadUInt64()

            if (($flags -band 1UL) -ne 0UL) {
                throw "Expected a non-self-extracting single-file publish in '$CanonicalDistDir', but bundle flags '$flags' enable extraction compatibility."
            }

            if ($headerDepsOffset -le 0 -or $headerDepsSize -le 0 -or $headerRuntimeConfigOffset -le 0 -or $headerRuntimeConfigSize -le 0) {
                throw "Single-file bundle header in '$ExePath' is missing valid deps.json or runtimeconfig.json locations."
            }

            $bundledAssemblies = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
            $depsEntry = $null
            $runtimeConfigEntry = $null

            for ($k = 0; $k -lt $fileCount; $k++) {
                $entryOffset = $br.ReadInt64()
                $entrySize = $br.ReadInt64()
                $entryCompressedSize = if ($majorVersion -ge 6) { $br.ReadInt64() } else { 0L }
                $entryType = $br.ReadByte()
                $entryRelativePath = ($br.ReadString()) -replace '\\', '/'

                if ($entryOffset -lt 0 -or $entrySize -lt 0 -or $entryCompressedSize -lt 0) {
                    throw "Single-file bundle entry '$entryRelativePath' has negative offset or size."
                }

                $storedSize = if ($entryCompressedSize -gt 0) { $entryCompressedSize } else { $entrySize }
                if ($entryOffset -gt $exeBytes.LongLength -or $storedSize -gt ($exeBytes.LongLength - $entryOffset)) {
                    throw "Single-file bundle entry '$entryRelativePath' exceeds executable size."
                }

                switch ($entryType) {
                    1 {
                        [void]$bundledAssemblies.Add($entryRelativePath)
                    }
                    3 {
                        if ($null -ne $depsEntry) {
                            throw "Single-file bundle in '$ExePath' declares multiple DepsJson entries."
                        }

                        $depsEntry = [pscustomobject]@{
                            Path           = $entryRelativePath
                            Offset         = $entryOffset
                            Size           = $entrySize
                            CompressedSize = $entryCompressedSize
                        }
                    }
                    4 {
                        if ($null -ne $runtimeConfigEntry) {
                            throw "Single-file bundle in '$ExePath' declares multiple RuntimeConfigJson entries."
                        }

                        $runtimeConfigEntry = [pscustomobject]@{
                            Path           = $entryRelativePath
                            Offset         = $entryOffset
                            Size           = $entrySize
                            CompressedSize = $entryCompressedSize
                        }
                    }
                    default {
                        throw "Expected a non-self-extracting single-file publish in '$CanonicalDistDir', but bundle entry '$entryRelativePath' has unsupported type $entryType."
                    }
                }
            }

            if ($null -eq $depsEntry -or $null -eq $runtimeConfigEntry) {
                throw "Single-file bundle in '$ExePath' is missing embedded Narrator.deps.json or Narrator.runtimeconfig.json."
            }

            if ($depsEntry.Path -ine 'Narrator.deps.json' -or $depsEntry.Offset -ne $headerDepsOffset -or $depsEntry.Size -ne $headerDepsSize) {
                throw "Single-file bundle deps.json entry does not match header location in '$ExePath'."
            }

            if ($runtimeConfigEntry.Path -ine 'Narrator.runtimeconfig.json' -or $runtimeConfigEntry.Offset -ne $headerRuntimeConfigOffset -or $runtimeConfigEntry.Size -ne $headerRuntimeConfigSize) {
                throw "Single-file bundle runtimeconfig.json entry does not match header location in '$ExePath'."
            }

            $depsText = Read-BundleEntryText -ExeBytes $exeBytes -Entry $depsEntry -EntryLabel $depsEntry.Path
            $runtimeConfigText = Read-BundleEntryText -ExeBytes $exeBytes -Entry $runtimeConfigEntry -EntryLabel $runtimeConfigEntry.Path

            return [pscustomobject]@{
                DepsJson          = $depsText | ConvertFrom-Json
                RuntimeConfigJson = $runtimeConfigText | ConvertFrom-Json
                BundledAssemblies = $bundledAssemblies
            }
        }
        finally {
            $br.Dispose()
            $ms.Dispose()
        }
    }

    throw "Expected a single-file self-contained publish in '$CanonicalDistDir', but 'Narrator.exe' does not contain a .NET single-file bundle."
}

function Get-MinimalRuntimeFiles {
    param(
        [Parameter(Mandatory)]
        [string]$CanonicalDistDir,

        [Parameter(Mandatory)]
        [string]$CanonicalLiveConfigPath
    )

    $exePath = Join-Path $CanonicalDistDir 'Narrator.exe'
    if (-not (Test-Path -LiteralPath $exePath -PathType Leaf)) {
        throw "Required file not found: $exePath"
    }

    $canonicalExePath = Resolve-CanonicalPath -Path $exePath
    if (-not (Test-PathUnderDirectory -CandidatePath $canonicalExePath -DirectoryPath $CanonicalDistDir)) {
        throw "Runtime file 'Narrator.exe' resolves outside '$CanonicalDistDir' ('$canonicalExePath')."
    }

    $bundle = Read-SingleFileBundleMetadata -ExePath $canonicalExePath -CanonicalDistDir $CanonicalDistDir
    $runtimeConfig = $bundle.RuntimeConfigJson
    $runtimeOptionsProp = $runtimeConfig.PSObject.Properties['runtimeOptions']
    if ($null -eq $runtimeOptionsProp -or $null -eq $runtimeOptionsProp.Value) {
        throw "Invalid embedded runtimeconfig (missing 'runtimeOptions') in '$canonicalExePath'."
    }

    $runtimeOptions = $runtimeOptionsProp.Value
    if ($null -ne $runtimeOptions.PSObject.Properties['frameworks'] -or $null -ne $runtimeOptions.PSObject.Properties['framework']) {
        throw "Expected a self-contained publish in '$CanonicalDistDir', but a framework-dependent target framework declaration was found in embedded Narrator.runtimeconfig.json."
    }

    $includedFrameworksProp = $runtimeOptions.PSObject.Properties['includedFrameworks']
    if ($null -eq $includedFrameworksProp -or -not ($includedFrameworksProp.Value -is [System.Array]) -or $includedFrameworksProp.Value.Length -eq 0) {
        throw "Expected a self-contained publish in '$CanonicalDistDir', but no 'includedFrameworks' declaration was found in embedded Narrator.runtimeconfig.json."
    }

    $deps = $bundle.DepsJson
    $runtimeTargetProp = $deps.PSObject.Properties['runtimeTarget']
    if ($null -eq $runtimeTargetProp -or $null -eq $runtimeTargetProp.Value) {
        throw "Invalid embedded deps file (missing 'runtimeTarget') in '$canonicalExePath'."
    }

    $targetName = [string]$runtimeTargetProp.Value.name
    if ([string]::IsNullOrWhiteSpace($targetName) -or $targetName -notlike '*/win-x64') {
        throw "Expected a win-x64 publish in '$CanonicalDistDir', but embedded Narrator.deps.json targets '$targetName'."
    }

    $targetsProp = $deps.PSObject.Properties['targets']
    $targetSectionProp = if ($null -ne $targetsProp -and $null -ne $targetsProp.Value) {
        $targetsProp.Value.PSObject.Properties[$targetName]
    }
    else {
        $null
    }

    if ($null -eq $targetSectionProp -or $null -eq $targetSectionProp.Value) {
        throw "Target section '$targetName' not found in embedded Narrator.deps.json."
    }

    foreach ($requiredBundledAssembly in @('Narrator.dll', 'Narrator.Core.dll', 'System.Private.CoreLib.dll')) {
        if (-not $bundle.BundledAssemblies.Contains($requiredBundledAssembly)) {
            throw "Expected a self-contained single-file publish in '$CanonicalDistDir', but '$requiredBundledAssembly' was not found as a bundled assembly in Narrator.exe."
        }
    }

    $relativeFiles = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    [void]$relativeFiles.Add('Narrator.exe')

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

                if ($sectionName -eq 'native' -or -not $bundle.BundledAssemblies.Contains($fileName)) {
                    [void]$relativeFiles.Add($fileName)
                }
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
                        throw "Invalid resource locale '$locale' in embedded Narrator.deps.json."
                    }

                    $relativePath = "$locale/$fileName"
                }
                else {
                    $relativePath = $fileName
                }

                if (-not $bundle.BundledAssemblies.Contains($relativePath)) {
                    [void]$relativeFiles.Add($relativePath)
                }
            }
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
