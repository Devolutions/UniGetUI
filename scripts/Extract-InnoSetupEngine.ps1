[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $InstallerPath,
    [Parameter(Mandatory)][string] $DestinationPath
)

$ErrorActionPreference = 'Stop'
$maxSize = 64MB

if (-not ('UniGetUI.InnoSetupNativeResources' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace UniGetUI
{
    public static class InnoSetupNativeResources
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

        [DllImport("kernel32.dll", EntryPoint = "FindResourceW", ExactSpelling = true, SetLastError = true)]
        public static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint SizeofResource(IntPtr module, IntPtr resource);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr LoadResource(IntPtr module, IntPtr resource);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr LockResource(IntPtr resourceData);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FreeLibrary(IntPtr module);
    }
}
'@
}

function Read-UInt16([byte[]] $Bytes, [long] $Offset) {
    if ($Offset -lt 0 -or $Offset + 2 -gt $Bytes.LongLength) {
        throw 'Unexpected end of Inno Setup installer.'
    }
    return [BitConverter]::ToUInt16($Bytes, [int]$Offset)
}

function Read-UInt32([byte[]] $Bytes, [long] $Offset) {
    if ($Offset -lt 0 -or $Offset + 4 -gt $Bytes.LongLength) {
        throw 'Unexpected end of Inno Setup installer.'
    }
    return [BitConverter]::ToUInt32($Bytes, [int]$Offset)
}

function Read-UInt64([byte[]] $Bytes, [long] $Offset) {
    if ($Offset -lt 0 -or $Offset + 8 -gt $Bytes.LongLength) {
        throw 'Unexpected end of Inno Setup installer.'
    }
    return [BitConverter]::ToUInt64($Bytes, [int]$Offset)
}

function Get-Crc32([byte[]] $Bytes) {
    [uint32]$crc = [uint32]::MaxValue
    foreach ($value in $Bytes) {
        $index = [int](($crc -band 0xff) -bxor [uint32]$value)
        $crc = [uint32](([uint64]$crc -shr 8) -bxor [uint64]$script:Crc32Table[$index])
    }
    return [uint32]($crc -bxor [uint32]::MaxValue)
}

function Get-LoaderOffsetTable([string] $Path) {
    $module = [UniGetUI.InnoSetupNativeResources]::LoadLibraryEx(
        [IO.Path]::GetFullPath($Path), [IntPtr]::Zero, 0x2)
    if ($module -eq [IntPtr]::Zero) {
        throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }

    try {
        $resource = [UniGetUI.InnoSetupNativeResources]::FindResource(
            $module, [IntPtr]::new(11111), [IntPtr]::new(10))
        if ($resource -eq [IntPtr]::Zero) {
            throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
        }
        $size = [UniGetUI.InnoSetupNativeResources]::SizeofResource($module, $resource)
        if ($size -ne 64) {
            throw "Unsupported Inno Setup loader-table size: $size."
        }
        $loaded = [UniGetUI.InnoSetupNativeResources]::LoadResource($module, $resource)
        $pointer = [UniGetUI.InnoSetupNativeResources]::LockResource($loaded)
        if ($pointer -eq [IntPtr]::Zero) {
            throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
        }
        $table = [byte[]]::new(64)
        [Runtime.InteropServices.Marshal]::Copy($pointer, $table, 0, $table.Length)
        return ,$table
    } finally {
        [void][UniGetUI.InnoSetupNativeResources]::FreeLibrary($module)
    }
}

$script:Crc32Table = [uint32[]]::new(256)
for ($n = 0; $n -lt 256; $n++) {
    [uint32]$entry = $n
    for ($bit = 0; $bit -lt 8; $bit++) {
        if ($entry -band 1) {
            $entry = [uint32](([uint64]$entry -shr 1) -bxor 0xedb88320L)
        } else {
            $entry = [uint32]($entry -shr 1)
        }
    }
    $script:Crc32Table[$n] = $entry
}

$installer = (Resolve-Path -LiteralPath $InstallerPath).Path
$destination = [IO.Path]::GetFullPath($DestinationPath)
$image = [IO.File]::ReadAllBytes($installer)
if ((Read-UInt16 $image 0) -ne 0x5a4d) {
    throw 'The specified installer does not contain a valid PE image.'
}
$peOffset = Read-UInt32 $image 0x3c
if ((Read-UInt32 $image $peOffset) -ne 0x00004550) {
    throw 'The specified installer does not contain a valid PE image.'
}
$table = Get-LoaderOffsetTable $installer

if ([Convert]::ToHexString([byte[]]$table[0..11]) -ne '72446C507453CDE6D77B0B2A' -or
    (Read-UInt32 $table 12) -ne 2 -or
    (Get-Crc32 ([byte[]]$table[0..59])) -ne (Read-UInt32 $table 60)) {
    throw 'Invalid or unsupported Inno Setup loader offset table.'
}

$minimumInstallerSize = Read-UInt64 $table 16
$blockOffset = Read-UInt64 $table 24
$engineSize = Read-UInt32 $table 32
$expectedEngineCrc = Read-UInt32 $table 36
if ($minimumInstallerSize -gt $image.LongLength -or $engineSize -eq 0 -or $engineSize -gt $maxSize -or
    $blockOffset -gt ($image.LongLength - 13)) {
    throw 'The Inno Setup embedded-engine bounds are invalid.'
}

$blockHeaderCrc = Read-UInt32 $image $blockOffset
$blockHeader = [byte[]]$image[($blockOffset + 4)..($blockOffset + 12)]
$storedSize = Read-UInt64 $blockHeader 0
if ((Get-Crc32 $blockHeader) -ne $blockHeaderCrc -or $blockHeader[8] -ne 1 -or
    $storedSize -eq 0 -or $storedSize -gt $maxSize -or
    $blockOffset + 13 + $storedSize -gt $image.LongLength) {
    throw 'The Inno Setup embedded-engine compression header is invalid or unsupported.'
}

$compressedPayload = [IO.MemoryStream]::new()
try {
    $position = [long]$blockOffset + 13
    $remaining = $storedSize
    while ($remaining -gt 0) {
        $chunkSize = [int][Math]::Min(4100L, $remaining)
        if ($chunkSize -le 4) {
            throw 'The Inno Setup embedded-engine chunk is truncated.'
        }
        $chunk = [byte[]]$image[$position..($position + $chunkSize - 1)]
        if ((Get-Crc32 ([byte[]]$chunk[4..($chunk.Length - 1)])) -ne (Read-UInt32 $chunk 0)) {
            throw 'The Inno Setup embedded-engine chunk checksum is invalid.'
        }
        $compressedPayload.Write($chunk, 4, $chunk.Length - 4)
        $position += $chunkSize
        $remaining -= $chunkSize
    }
    $payload = $compressedPayload.ToArray()
} finally {
    $compressedPayload.Dispose()
}

if ($payload.Length -le 5 -or $payload[0] -ge 225 -or
    (Read-UInt32 $payload 1) -eq 0 -or (Read-UInt32 $payload 1) -gt $maxSize) {
    throw 'The Inno Setup embedded-engine LZMA properties are invalid.'
}

$sevenZip = Get-Command 7z.exe -ErrorAction Stop
$temporary = [IO.Directory]::CreateTempSubdirectory('unigetui-inno-')
try {
    $archivePath = Join-Path $temporary.FullName 'setup-engine.lzma'
    $archive = [IO.MemoryStream]::new()
    try {
        $archive.Write($payload, 0, 5)
        $sizeBytes = [BitConverter]::GetBytes([uint64]$engineSize)
        $archive.Write($sizeBytes, 0, $sizeBytes.Length)
        $archive.Write($payload, 5, $payload.Length - 5)
        [IO.File]::WriteAllBytes($archivePath, $archive.ToArray())
    } finally {
        $archive.Dispose()
    }

    $arguments = @('x', '-y', "-o$($temporary.FullName)", $archivePath)
    $output = & $sevenZip.Source @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "7-Zip could not decompress the embedded setup engine: $output"
    }

    $decompressedPath = Join-Path $temporary.FullName 'setup-engine'
    if (-not (Test-Path -LiteralPath $decompressedPath -PathType Leaf)) {
        throw '7-Zip completed without producing the embedded setup engine.'
    }
    $engine = [IO.File]::ReadAllBytes($decompressedPath)
    if ($engine.LongLength -ne $engineSize -or $engine[0] -ne 0x4d -or $engine[1] -ne 0x5a) {
        throw 'The decompressed Inno Setup engine has an invalid PE header or size.'
    }

    # Undo the CALL/JMP transform used by Inno Setup's LZMA compressor.
    for ($i = 0; $i -lt $engine.Length - 4; $i++) {
        if ($engine[$i] -ne 0xe8 -and $engine[$i] -ne 0xe9) {
            continue
        }
        if ($engine[$i + 4] -ne 0 -and $engine[$i + 4] -ne 0xff) {
            $i += 4
            continue
        }

        $relative = [uint32]([int]$engine[$i + 1] -bor
            (([int]$engine[$i + 2]) -shl 8) -bor
            (([int]$engine[$i + 3]) -shl 16))
        $relative = [uint32](([uint64]$relative - [uint64]($i + 5)) -band 0xffffff)
        if ($relative -band 0x800000) {
            $engine[$i + 4] = [byte]($engine[$i + 4] -bxor 0xff)
        }
        $engine[$i + 1] = [byte]($relative -band 0xff)
        $engine[$i + 2] = [byte](($relative -shr 8) -band 0xff)
        $engine[$i + 3] = [byte](($relative -shr 16) -band 0xff)
        $i += 4
    }

    $actualEngineCrc = Get-Crc32 $engine
    if ($actualEngineCrc -ne $expectedEngineCrc) {
        throw ("The embedded setup engine CRC was 0x{0:X8}, expected 0x{1:X8}." -f $actualEngineCrc, $expectedEngineCrc)
    }
    $destinationDirectory = Split-Path -Parent $destination
    if ($destinationDirectory -and -not (Test-Path -LiteralPath $destinationDirectory -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $destinationDirectory -Force
    }
    [IO.File]::WriteAllBytes($destination, $engine)
} finally {
    $temporary.Delete($true)
}
