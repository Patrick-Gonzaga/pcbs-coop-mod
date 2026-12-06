param([switch]$Desinstalar, [string]$GameDir = "", [string]$Host_ = "", [string]$Nome = "", [switch]$Silencioso)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, Microsoft.VisualBasic
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

function Test-Game($d) { $d -and (Test-Path (Join-Path $d 'PCBS.exe')) -and (Test-Path (Join-Path $d 'PCBS_Data')) }

function Find-Game {
    $c = New-Object System.Collections.ArrayList
    # Epic Games
    $man = 'C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests'
    if (Test-Path $man) {
        foreach ($f in Get-ChildItem $man -Filter *.item -ErrorAction SilentlyContinue) {
            try { $j = Get-Content $f.FullName -Raw | ConvertFrom-Json
                  if ($j.DisplayName -match 'PC Building') { [void]$c.Add($j.InstallLocation) } } catch {}
        }
    }
    # Steam
    $steam = @()
    foreach ($k in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') {
        try { $p = (Get-ItemProperty $k -ErrorAction Stop); foreach ($n in 'SteamPath','InstallPath') { if ($p.$n) { $steam += $p.$n } } } catch {}
    }
    foreach ($s in ($steam | Select-Object -Unique)) {
        [void]$c.Add((Join-Path $s 'steamapps\common\PC Building Simulator'))
        $vdf = Join-Path $s 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                [void]$c.Add((Join-Path ($m.Groups[1].Value -replace '\\','\') 'steamapps\common\PC Building Simulator'))
            }
        }
    }
    # Locais comuns em todos os discos
    foreach ($dr in (Get-PSDrive -PSProvider FileSystem).Root) {
        foreach ($sub in 'PCBuildingSimulator','PC Building Simulator','Games\PCBuildingSimulator','Games\PC Building Simulator','Epic Games\PCBuildingSimulator','Program Files\Epic Games\PCBuildingSimulator','SteamLibrary\steamapps\common\PC Building Simulator') {
            [void]$c.Add((Join-Path $dr $sub))
        }
    }
    foreach ($d in $c) { if (Test-Game $d) { return $d } }
    return $null
}

function Normalize-Path($p) {
    if (-not $p) { return $null }
    $p = $p.Trim().Trim('"').Trim("'").Trim()
    if (-not $p) { return $null }
    try {
        if (Test-Path $p -PathType Leaf) { $p = Split-Path -Parent $p }          # colou o caminho do PCBS.exe
        if ((Split-Path -Leaf $p) -eq 'PCBS_Data') { $p = Split-Path -Parent $p }  # colou PCBS_Data
        if ((Split-Path -Leaf $p) -eq 'Managed' -and (Split-Path -Leaf (Split-Path -Parent $p)) -eq 'PCBS_Data') { $p = Split-Path -Parent (Split-Path -Parent $p) }
    } catch {}
    return $p
}

function Pick-Folder {
    $owner = New-Object System.Windows.Forms.Form
    $owner.TopMost = $true; $owner.ShowInTaskbar = $false
    $owner.StartPosition = 'CenterScreen'; $owner.Size = New-Object Drawing.Size(1,1); $owner.Opacity = 0
    $owner.Show()
    $fb = New-Object System.Windows.Forms.FolderBrowserDialog
    $fb.Description = 'Selecione a pasta do PC Building Simulator (a que contem o PCBS.exe)'
    $fb.ShowNewFolderButton = $false
    $r = $fb.ShowDialog($owner)
    $owner.Close()
    if ($r -eq 'OK') { return $fb.SelectedPath }
    return $null
}

function Search-Drives {
    # busca rapida (ate 2 niveis de pasta) por PCBS.exe em todos os discos
    foreach ($dr in (Get-PSDrive -PSProvider FileSystem).Root) {
        try {
            foreach ($d1 in Get-ChildItem $dr -Directory -ErrorAction SilentlyContinue) {
                if ($d1.Name -in 'Windows','$Recycle.Bin','System Volume Information') { continue }
                if (Test-Game $d1.FullName) { return $d1.FullName }
                foreach ($d2 in Get-ChildItem $d1.FullName -Directory -ErrorAction SilentlyContinue) {
                    if (Test-Game $d2.FullName) { return $d2.FullName }
                }
            }
        } catch {}
    }
    return $null
}

function Ask-Game {
    for ($i = 1; $i -le 4; $i++) {
        Write-Host ''
        Write-Host 'Nao consegui achar o jogo sozinho. Informe a pasta onde esta o PCBS.exe:' -ForegroundColor Yellow
        Write-Host '  - cole o caminho aqui e aperte ENTER (ex: D:\Games\PC Building Simulator), ou'
        Write-Host '  - aperte so ENTER para abrir uma janela e escolher a pasta.'
        $in = Read-Host 'Caminho'
        $cand = $null
        if ([string]::IsNullOrWhiteSpace($in)) { $cand = Pick-Folder } else { $cand = $in }
        $cand = Normalize-Path $cand
        if (Test-Game $cand) { return $cand }
        if ($cand) { Write-Host "Essa pasta nao parece ser a do jogo (falta PCBS.exe ou PCBS_Data): $cand" -ForegroundColor Red }
        else { Write-Host 'Nenhuma pasta escolhida.' -ForegroundColor Red }
    }
    return $null
}

Write-Host '=== PCBS Coop ===' -ForegroundColor Cyan
$GameDir = Normalize-Path $GameDir
if (-not (Test-Game $GameDir)) { $GameDir = Find-Game }
if (-not (Test-Game $GameDir)) { Write-Host 'Procurando o jogo nos discos...'; $GameDir = Search-Drives }
if (-not (Test-Game $GameDir)) { $GameDir = Ask-Game }
if (-not (Test-Game $GameDir)) { Write-Host 'Nao foi possivel localizar o jogo. Nada foi alterado.' -ForegroundColor Red; exit 1 }
Write-Host "Jogo encontrado: $GameDir"

$rodando = Get-Process PCBS -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($GameDir, [StringComparison]::OrdinalIgnoreCase) }
if ($rodando) { Write-Host 'O jogo esta aberto. Feche o PC Building Simulator e rode de novo.' -ForegroundColor Red; exit 1 }

if ($Desinstalar) {
    foreach ($p in 'BepInEx','winhttp.dll','doorstop_config.ini','.doorstop_version','changelog.txt') {
        $t = Join-Path $GameDir $p
        if (Test-Path $t) { Remove-Item $t -Recurse -Force }
    }
    Write-Host 'Mod removido. O jogo e os saves nao foram tocados.' -ForegroundColor Green
    exit 0
}

# --- instalar ---
$payload = Join-Path $here 'payload'
if (-not (Test-Path "$payload\plugin\PCBSCoop.dll")) { Write-Host 'Pacote incompleto: extraia o ZIP inteiro antes de instalar.' -ForegroundColor Red; exit 1 }

foreach ($f in 'winhttp.dll','doorstop_config.ini','.doorstop_version','changelog.txt') {
    Copy-Item (Join-Path $payload $f) (Join-Path $GameDir $f) -Force
}
Copy-Item (Join-Path $payload 'BepInEx') $GameDir -Recurse -Force
$plug = Join-Path $GameDir 'BepInEx\plugins\PCBSCoop'
New-Item -ItemType Directory -Force $plug | Out-Null
Copy-Item "$payload\plugin\PCBSCoop.dll" $plug -Force

# --- configuracao ---
$cfgDir = Join-Path $GameDir 'BepInEx\config'
New-Item -ItemType Directory -Force $cfgDir | Out-Null
$cfg = Join-Path $cfgDir 'com.patrick.pcbscoop.cfg'
if (-not $Silencioso -and -not $Nome) {
    $Nome = [Microsoft.VisualBasic.Interaction]::InputBox('Seu nome no jogo (os amigos vao ver):', 'PCBS Coop', $env:USERNAME)
}
if (-not $Nome) { $Nome = $env:USERNAME }
if (-not $Silencioso -and -not $Host_) {
    $Host_ = [Microsoft.VisualBasic.Interaction]::InputBox("IP de quem vai ser o HOST (ZeroTier/Radmin/Tailscale).`nSe VOCE vai ser o host, deixe 127.0.0.1:", 'PCBS Coop', '127.0.0.1')
}
if (-not $Host_) { $Host_ = '127.0.0.1' }
$txt = "[Coop]`r`n`r`nNome = $Nome`r`n`r`nEnderecoDoHost = $Host_`r`n`r`nPorta = 27015`r`n"
[IO.File]::WriteAllText($cfg, $txt, (New-Object Text.UTF8Encoding($false)))

Write-Host ''
Write-Host 'INSTALADO COM SUCESSO!' -ForegroundColor Green
Write-Host 'No jogo: F8 = ser host | F9 = entrar no host | F10 = sair | F7 = esconder painel'
Write-Host "Para mudar o IP depois: edite $cfg"
