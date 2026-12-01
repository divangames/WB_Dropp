param([ValidateRange(1,5)][int]$Action, [string]$Message)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Set-Location -LiteralPath $root
$project = 'src/WBDropp/WBDropp.csproj'
$version = ([xml](Get-Content -Raw -LiteralPath $project)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Проверьте Version в WBDropp.csproj.' }
$tag = "v$version"
$dist = Join-Path $root 'dist'
$payload = Join-Path $dist "win-x64-$tag"
$stamp = Join-Path $dist "win-x64-$tag.json"
$zip = Join-Path $dist "WBDropp-$tag-win-x64.zip"
$setup = Join-Path $dist "WBDropp-$tag-Setup.exe"
$repo = 'divangames/WB_Dropp'

function Run([string]$program, [string[]]$arguments) {
    & $program @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Команда «$program $($arguments[0])» завершилась с кодом $LASTEXITCODE." }
}

function Fingerprint($files, $base) {
    $rows = foreach ($file in ($files | Sort-Object FullName -Unique)) {
        $file.FullName.Substring($base.Length) + ' ' + (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($rows -join "`n")))) }
    finally { $sha.Dispose() }
}

function SourceHash {
    $files = @(Get-ChildItem src,tests -File -Recurse | Where-Object FullName -NotMatch '[\\/](bin|obj)[\\/]')
    $files += @(Get-ChildItem droplers/*.exe,README.md,LICENSE,WBDropp.sln,tools/menu.ps1 -File)
    Fingerprint $files $root
}

function EnsureBuild([switch]$Force) {
    $sourceHash = SourceHash
    if (!$Force -and (Test-Path $stamp) -and (Test-Path "$payload/WB Dropp.exe")) {
        try {
            $saved = Get-Content -LiteralPath $stamp -Raw | ConvertFrom-Json
            if ($saved.source -eq $sourceHash -and $saved.output -eq (Fingerprint (Get-ChildItem $payload -Recurse -File) $payload)) {
                Write-Host "Используется готовый билд $tag."
                return
            }
        } catch { Write-Host 'Обновляю данные сборки.' }
    }
    Run dotnet @('build','WBDropp.sln','-c','Release')
    if (Test-Path Tets) {
        $sample = @(Get-ChildItem promts -Directory -ErrorAction SilentlyContinue | Select-Object -First 1)
        $testArgs = @('run','--project','tests/WBDropp.SmokeTests','-c','Release','--no-build','--','Tets')
        if ($sample) { $testArgs += $sample[0].FullName }
        Run dotnet $testArgs
    }
    $stage = Join-Path $dist ("publish-" + [guid]::NewGuid())
    Run dotnet @('publish',$project,'-c','Release','-r','win-x64','--self-contained','true','--no-restore','-o',$stage)
    Get-ChildItem $stage -Filter '*.pdb' -File | Remove-Item
    Copy-Item README.md,LICENSE -Destination $stage
    $outputHash = Fingerprint (Get-ChildItem $stage -File -Recurse) $stage
    if ($sourceHash -ne (SourceHash)) { throw 'Исходники изменились во время сборки. Повторите сборку.' }
    if (Test-Path $payload) {
        # Keep the previous usable build until the new publish succeeds.
        $backup = Join-Path $dist ("previous-" + [guid]::NewGuid())
        Move-Item -LiteralPath $payload -Destination $backup
    }
    try { Move-Item -LiteralPath $stage -Destination $payload }
    catch { if ($backup) { Move-Item -LiteralPath $backup -Destination $payload }; throw }
    if ($backup -and (Split-Path (Resolve-Path $backup).Path) -eq $dist) { Remove-Item -LiteralPath $backup -Recurse -Force }
    @{source=$sourceHash;output=$outputHash} | ConvertTo-Json | Set-Content -LiteralPath $stamp
    Write-Host "Готовый билд: $payload"
}

function Installer {
    EnsureBuild
    $candidates = @((Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source,
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe")
    $compiler = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (!$compiler) { throw 'Для создания установщика установите Inno Setup 6.3 или новее.' }
    Run $compiler @("/DAppVersion=$version","/DPayload=$payload",'tools/installer.iss')
    Write-Host "Установщик: $setup"
}

function CheckOrigin {
    $remote = git remote get-url --push origin
    if ($LASTEXITCODE -ne 0 -or $remote -notmatch '^(https://github\.com/|git@github\.com:)divangames/WB_Dropp(\.git)?/?$') {
        throw 'Для публикации origin должен указывать на divangames/WB_Dropp.'
    }
}

function CommitPush([string]$commitMessage) {
    CheckOrigin
    $branch = git branch --show-current
    if (!$branch) { throw 'Сначала переключитесь на ветку Git.' }
    # Include project sources and tracked deletions. Product photos are local inputs.
    Run git @('add','-u')
    Run git @('add','--','src','tests','tools','WB Dropp.bat','WBDropp.sln','README.md','CHANGELOG.md','LICENSE','.gitignore','.gitattributes','droplers/*.exe')
    git diff --cached --quiet
    if ($LASTEXITCODE -eq 1) { Run git @('commit','-m',$commitMessage) }
    elseif ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать индекс Git.' }
    Run git @('push','-u','origin',$branch)
}

function Release {
    CheckOrigin
    Run gh @('auth','status','--hostname','github.com')
    Write-Host "Собираю установщик для релиза $tag."
    Installer
    Write-Host "Создание ZIP для автообновления."
    Compress-Archive -Path "$payload\*" -DestinationPath $zip -Force
    CommitPush "WB Dropp $tag"
    $headCommit = git rev-parse HEAD
    $existing = git tag --list $tag
    if ($existing) {
        if ((git rev-list -1 $tag) -ne $headCommit) { throw "Тег $tag уже занят другой версией. Увеличьте Version в проекте." }
    } else { Run git @('tag','-a',$tag,'-m',"WB Dropp $tag") }
    Run git @('push','origin',"refs/tags/$tag")
    $previousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $releaseDraft = gh release view $tag --repo $repo --json isDraft --jq '.isDraft' 2>$null
    $viewCode = $LASTEXITCODE
    $ErrorActionPreference = $previousPreference
    if ($viewCode -ne 0) {
        Run gh @('release','create',$tag,'--repo',$repo,'--verify-tag','--draft','--title',"WB Dropp $version",'--notes-file','CHANGELOG.md')
    } elseif ($releaseDraft -ne 'true') { Write-Host "Релиз $tag уже опубликован."; return }
    Run gh @('release','upload',$tag,$zip,$setup,'--repo',$repo,'--clobber')
    Run gh @('release','edit',$tag,'--repo',$repo,'--draft=false','--latest')
}

function Execute([int]$choice) {
    if ($choice -eq 1) { Run dotnet @('run','--project',$project); return }
    [IO.Directory]::CreateDirectory($dist) | Out-Null
    $lock = [IO.File]::Open((Join-Path $dist 'menu.lock'),'OpenOrCreate','ReadWrite','None')
    try {
        switch ($choice) {
            2 { EnsureBuild -Force }
            3 { Installer }
            4 { Release }
            5 {
                $msg = $Message
                if (!$msg) { $msg = Read-Host 'Комментарий к коммиту (Enter — автоматически)' }
                if (!$msg) { $msg = "Обновление WB Dropp $tag" }
                CommitPush $msg
            }
        }
    } finally { $lock.Dispose() }
}

if ($Action) { Execute $Action; exit 0 }
while ($true) {
    Write-Host "`nWB Dropp $tag`n1. Запустить проект`n2. Собрать готовый билд`n3. Создать установщик`n4. Опубликовать релиз на GitHub`n5. Коммит и push на GitHub`n0. Выход"
    $answer = Read-Host 'Выберите пункт'
    if ($answer -eq '0') { break }
    if ($answer -match '^[1-5]$') {
        try { Execute ([int]$answer) } catch { Write-Host $_.Exception.Message -ForegroundColor Red }
    }
}
