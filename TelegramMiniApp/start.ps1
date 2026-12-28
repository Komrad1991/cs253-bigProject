param([ValidateSet("build","demo","live","menu","test")][string]$Mode = "demo")
$ErrorActionPreference = "Stop"
Push-Location (Split-Path $PSScriptRoot)
try {
    if ($Mode -ne "menu") {
        Push-Location frontend
        try {
            if (!(Test-Path node_modules/.bin/vite.cmd)) {
                npm ci --no-fund --no-audit
                if ($LASTEXITCODE) {throw "npm ci failed"}
            }
            npm run typecheck
            if ($LASTEXITCODE) {throw "TypeScript failed"}
            npm run build
            if ($LASTEXITCODE) {throw "Vite build failed"}
        } finally {Pop-Location}
    }
    dotnet build TelegramMiniApp -c Release --verbosity quiet
    if ($LASTEXITCODE) {throw "dotnet build failed"}
    $dll = "TelegramMiniApp/bin/Release/net11.0/TelegramMiniApp.dll"
    if ($Mode -eq "build") { return }
    switch ($Mode) {
        "demo" {dotnet $dll --demo}
        "live" {dotnet $dll}
        "menu" {dotnet $dll --menu}
        "test" {python -X utf8 TelegramMiniApp/check.py}
    }
    if ($LASTEXITCODE) {throw "Mini App failed"}
} finally {Pop-Location}

