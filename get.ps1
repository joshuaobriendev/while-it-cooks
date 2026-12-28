# Installs or updates While It Cooks. Run it in PowerShell:
#   irm https://raw.githubusercontent.com/joshuaobriendev/while-it-cooks/main/get.ps1 | iex
# It downloads this repo to a while-it-cooks folder in your home folder and runs install.ps1 there.

# Everything is inside one block, so nothing changes in the PowerShell window you paste this into.
& {
    $ErrorActionPreference = 'Stop'
    $zipUrl = 'https://github.com/joshuaobriendev/while-it-cooks/archive/refs/heads/main.zip'
    $folder = Join-Path $HOME 'while-it-cooks'

    # Look before downloading: never write over a git clone or over someone else's files.
    if (Test-Path -LiteralPath (Join-Path $folder '.git')) {
        Write-Host "$folder is a git clone, so nothing was changed. In that folder, run 'git pull' and then install.ps1."
        return
    }
    $ours = Test-Path -LiteralPath (Join-Path $folder 'reels.cs')
    if ((Test-Path -LiteralPath $folder) -and -not $ours) {
        if ((Test-Path -LiteralPath $folder -PathType Leaf) -or @(Get-ChildItem -LiteralPath $folder -Force).Count) {
            Write-Host "$folder already exists and isn't While It Cooks, so nothing was changed. Move it and try again."
            return
        }
    }

    $temp = Join-Path ([IO.Path]::GetTempPath()) ('while-it-cooks-' + [Guid]::NewGuid())
    $tls = [Net.ServicePointManager]::SecurityProtocol
    try {
        # 1. Download and unpack into a temporary folder.
        Write-Host 'Downloading...'
        New-Item -ItemType Directory -Path $temp | Out-Null
        [Net.ServicePointManager]::SecurityProtocol = $tls -bor [Net.SecurityProtocolType]::Tls12
        $zip = Join-Path $temp 'main.zip'
        (New-Object Net.WebClient).DownloadFile($zipUrl, $zip)

        Write-Host 'Unpacking...'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, (Join-Path $temp 'new'))
        $new = Join-Path $temp 'new\while-it-cooks-main'
        foreach ($needed in 'reels.cs', 'build.ps1', 'install.ps1') {
            if (-not (Test-Path -LiteralPath (Join-Path $new $needed))) { throw "the download is missing $needed" }
        }

        # 2. Stop the old background program, then copy the new files over. Your settings and log
        #    aren't part of the download, so they stay. If a copy fails, the old files are put back.
        $exe = Join-Path $folder 'reels.exe'
        if (Test-Path -LiteralPath $exe) {
            Write-Host 'Stopping the running copy...'
            & $exe stop
        }
        Write-Host 'Copying files...'
        $copied = @()
        $existed = Test-Path -LiteralPath $folder
        try {
            foreach ($file in [IO.Directory]::GetFiles($new, '*', 'AllDirectories')) {
                $name = $file.Substring($new.Length + 1)
                $to = Join-Path $folder $name
                $old = Join-Path (Join-Path $temp 'old') $name
                if (Test-Path -LiteralPath $to) {
                    [IO.Directory]::CreateDirectory((Split-Path $old)) | Out-Null
                    [IO.File]::Copy($to, $old)
                }
                [IO.Directory]::CreateDirectory((Split-Path $to)) | Out-Null
                [IO.File]::Copy($file, $to, $true)
                $copied += $name
            }
        } catch {
            if (-not $existed) { Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue }
            else {
                foreach ($name in $copied) {
                    $to = Join-Path $folder $name
                    $old = Join-Path (Join-Path $temp 'old') $name
                    try {
                        if (Test-Path -LiteralPath $old) { [IO.File]::Copy($old, $to, $true) } else { [IO.File]::Delete($to) }
                    } catch { Write-Host "Could not put back $to" }
                }
            }
            throw
        }

        # 3. Build it and add it to Claude Code.
        Write-Host 'Installing...'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $folder 'install.ps1')
        if ($LASTEXITCODE -ne 0) {
            Write-Host "The install step failed (see above). The files are in $folder; fix the problem and run this again."
            return
        }
        Write-Host "While It Cooks is in $folder. Run this same line again any time to update it."
    } catch {
        Write-Host "Install failed, nothing was installed or updated: $($_.Exception.Message)"
    } finally {
        [Net.ServicePointManager]::SecurityProtocol = $tls
        Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
    }
}
