# Installs or updates inventor-mcp and the Shaper add-in from the latest GitHub release:
#   irm https://raw.githubusercontent.com/Writerfrighter/TRC-Inventor-MCP/main/install.ps1 | iex
& {
    $ErrorActionPreference = 'Stop'
    if (-not (Get-Command uv -ErrorAction SilentlyContinue)) {
        Write-Host 'Installing uv (it runs the server)...'
        Invoke-RestMethod https://astral.sh/uv/install.ps1 | Invoke-Expression
        $env:Path = "$HOME\.local\bin;$env:Path"
    }
    $release = Invoke-RestMethod https://api.github.com/repos/Writerfrighter/TRC-Inventor-MCP/releases/latest
    $wheel = $release.assets | Where-Object name -like '*.whl' | Select-Object -First 1
    if (-not $wheel) { throw "Release $($release.tag_name) has no wheel to install." }
    Write-Host "Installing inventor-mcp $($release.tag_name)..."
    uv tool install $wheel.browser_download_url
    if ($LASTEXITCODE) { throw 'uv could not install inventor-mcp (its message is above). If a file is in use, close Claude and try again.' }
    # through Python: Smart App Control blocks the unsigned inventor-mcp.exe that uv creates
    & "$(uv tool dir)\inventor-mcp\Scripts\python.exe" -m inventor_mcp install
}
