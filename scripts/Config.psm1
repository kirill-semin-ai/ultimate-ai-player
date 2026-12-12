#requires -version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:Package = Split-Path -Parent $PSScriptRoot
$script:Utf8 = New-Object System.Text.UTF8Encoding($false, $true)
$script:Files = [ordered]@{
    'animejanai.conf' = 'animejanai/animejanai.conf'
    'mpv.conf' = 'portable_config/mpv.conf'
}

function Assert-PlainPath([string]$Path) {
    # Walk top-down, including the installation itself, before any write.
    $parent = [IO.Path]::GetDirectoryName($Path)
    if ($parent -and $parent -ne $Path) { Assert-PlainPath $parent }
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Путь содержит ссылку или точку повторного анализа: $Path"
    }
}

function Test-NetworkPath([string]$Path) {
    if ($Path.TrimStart() -match '^[/\\]{2}') { return $true }
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { return $false }
    $prefix = [regex]::Match($Path,'^([A-Za-z]):').Groups[1].Value
    if (!$prefix) { $prefix = $ExecutionContext.SessionState.Path.CurrentFileSystemLocation.Drive.Name }
    if (!$prefix) { return $false }
    $drive = Get-PSDrive -Name $prefix -PSProvider FileSystem -ErrorAction SilentlyContinue
    if ($drive -and ($drive.Root -match '^[/\\]{2}' -or $drive.DisplayRoot -match '^[/\\]{2}')) {
        return $true
    }
    if ($prefix -notmatch '^[A-Za-z]$') { return $false }
    [IO.DriveInfo]::new("${prefix}:\").DriveType -eq [IO.DriveType]::Network
}

function Get-InstallPath([string]$PlayerRoot) {
    if ($PlayerRoot.TrimStart() -match '^[A-Za-z][A-Za-z0-9+.-]*://|^[A-Za-z][A-Za-z0-9+.-]+:|::' -or
        (Test-NetworkPath $PlayerRoot)) {
        throw 'Укажите локальный диск установки.'
    }
    $item = Get-Item -LiteralPath $PlayerRoot -Force
    if ($item.PSProvider.Name -ne 'FileSystem' -or !$item.PSIsContainer) { throw 'Укажите локальный каталог установки.' }
    Assert-PlainPath $item.FullName
    $item.FullName
}

function Get-Digest([byte[]]$Bytes) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($algorithm.ComputeHash($Bytes))).Replace('-','').ToLowerInvariant() }
    finally { $algorithm.Dispose() }
}

function Get-TextFile([string]$Path) {
    $bytes = [IO.File]::ReadAllBytes($Path)
    if (($bytes -contains 0) -or $bytes.Length -eq 0) { throw "Ожидался непустой файл UTF-8: $Path" }
    $text = $script:Utf8.GetString($bytes)
    $bom = $text.Length -gt 0 -and $text[0] -eq [char]0xfeff
    if ($bom) { $text = $text.Substring(1) }
    $crlf = $text.Contains("`r`n")
    if ($crlf -and $text.Replace("`r`n", '').Contains("`n")) { throw "Смешанные окончания строк: $Path" }
    $text = $text.Replace("`r`n", "`n")
    if ($text.Contains("`r")) { throw "Неизвестный формат конца строки: $Path" }
    [pscustomobject]@{ Text=$text; Bom=$bom; Crlf=$crlf; Hash=(Get-Digest $bytes) }
}

function ConvertTo-FileBytes($File, [string]$Text) {
    if ($File.Crlf) { $Text = $Text.Replace("`n", "`r`n") }
    if ($File.Bom) { $Text = [string][char]0xfeff + $Text }
    ,$script:Utf8.GetBytes($Text)
}

function Read-PackageJson([string]$Relative) {
    [IO.File]::ReadAllText((Join-Path $script:Package $Relative),$script:Utf8) | ConvertFrom-Json
}

function Get-Property($Object,[string]$Name) {
    if ($null -eq $Object) { return }
    $p = $Object.PSObject.Properties[$Name]
    if ($null -ne $p) { $p.Value }
}

function Get-ComponentInfo([string]$Root) {
    $inference = Join-Path $Root 'animejanai/inference'
    $runtimeDir = $inference
    $builderDirs = @($inference)
    $index = Join-Path $inference 'aji-runtime.json'
    Assert-PlainPath $index
    if ([IO.File]::Exists($index)) {
        $store = [IO.File]::ReadAllText($index) | ConvertFrom-Json
        $trt = Get-Property $store 'trt'
        if ($trt) {
            $runtimeDir = [IO.Path]::Combine($inference,[string]$trt)
            $builderDirs = @(foreach ($p in (Get-Property $store 'trt_builder')) {
                if ($p) { [IO.Path]::Combine($inference,[string]$p) }
            })
        }
    }
    $hasBuilder = $false
    foreach ($dir in $builderDirs) {
        if (!(Test-NetworkPath $dir) -and [IO.Directory]::Exists($dir) -and
            @(Get-ChildItem -LiteralPath $dir -Filter '*nvinfer_builder_resource*' -File).Count -gt 0) { $hasBuilder = $true }
    }
    [pscustomobject]@{
        Aji=$true
        TensorRTRuntime=!(Test-NetworkPath $runtimeDir) -and [IO.File]::Exists([IO.Path]::Combine($runtimeDir,'nvinfer_11.dll'))
        TensorRTBuilderFiles=$hasBuilder
        Trtexec=[IO.File]::Exists([IO.Path]::Combine($inference,'trtexec.exe'))
    }
}

function Get-ModelsInfo([string]$Root,$Definition) {
    $known = (Read-PackageJson 'models/catalog.json').models
    foreach ($relative in $Definition.models) {
        if ($relative -notmatch '^(onnx|rife)/([A-Za-z0-9_.-]+\.onnx)$') { throw "Недопустимое имя модели: $relative" }
        $dir,$name = $Matches[1],$Matches[2]
        $path = Join-Path (Join-Path $Root 'animejanai') $relative
        Assert-PlainPath $path
        if (![IO.File]::Exists($path)) { throw "Отсутствует модель: $relative" }
        $row = @($known | Where-Object { $_.directory -eq $dir -and $_.file -eq $name })
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($row.Count -gt 1) { throw "Повторяющаяся модель в каталоге: $relative" }
        $expected = if ($row.Count -eq 1) { Get-Property $row[0] 'sha256' }
        $pinned = !!$expected
        if ($pinned -and ($expected -notmatch '^[a-f0-9]{64}$' -or $hash -ne $expected)) { throw "SHA-256 отличается от каталога: $relative" }
        if (!$pinned) { Write-Warning "Для $relative отсутствует эталонный SHA-256. Измерено: $hash" }
        [pscustomobject]@{File=$relative; SHA256=$hash; MatchesReference=$pinned}
    }
}

function Get-Sections([string]$Text) {
    # Match section headers as native/Lua read them, retaining the original body.
    [regex]::Matches($Text,'(?ms)^\[(?<name>[^\]\n]+)\][^\n]*(?:\n|$)(?<body>.*?)(?=^\[|\z)')
}

function Set-IniKey([string]$Section,[string]$Key,[string]$Value) {
    if ($Key -notmatch '^[a-zA-Z0-9_-]+$' -or $Value -match '[\r\n]') { throw 'Некорректный параметр INI.' }
    $rx = [regex]("(?m)^[ \t]*" + [regex]::Escape($Key) + '[ \t]*=[^\n]*$')
    if ($rx.Matches($Section).Count -gt 1) { throw "Повторяющийся ключ: $Key" }
    if ($rx.IsMatch($Section)) { return $rx.Replace($Section, [Text.RegularExpressions.MatchEvaluator]{ param($match) "$Key=$Value" }) }
    $Section.TrimEnd("`n") + "`n$Key=$Value`n"
}

function New-SlotPlan([string]$Text,$Definition,[string]$Profile,[switch]$Staging) {
    $cinema = [bool](Get-Property $Definition 'preserveUserColor')
    # libaji accepts indentation, mixed-case aliases and atoi suffixes. Reject
    # ambiguous slot spellings before choosing a supposedly empty user slot.
    foreach ($m in [regex]::Matches($Text,'(?mi)^[ \t]*\[[ \t]*((?:global|slot_)[^\]\n]*)\][^\n]*')) {
        if ($m.Value.TrimEnd() -cnotmatch '^\[(global|slot_[1-9][0-9]*)\]$') {
            throw "Неоднозначное имя секции animejanai.conf: $($m.Value)"
        }
    }
    $sections = @(Get-Sections $Text)
    $globals = @($sections | Where-Object { $_.Groups['name'].Value -eq 'global' })
    if ($globals.Count -ne 1 -or
        [regex]::Matches($globals[0].Value,'(?mi)^[ \t]*config_version[ \t]*=.+').Count -ne 1 -or
        $globals[0].Value -notmatch '(?mi)^[ \t]*config_version[ \t]*=[ \t]*3[ \t]*$') {
        throw 'Требуется один раздел [global] с config_version=3.'
    }
    $slots = @{}
    $owned = 0
    foreach ($section in $sections) {
        if ($section.Groups['name'].Value -notmatch '^slot_([1-9])$') { continue }
        $number = [int]$Matches[1]
        if ($slots.ContainsKey($number)) { throw "Повторяющийся раздел slot_$number." }
        $slots[$number] = $section
        $body = $section.Groups['body'].Value
        if ($cinema) {
            if ($body -match "(?m)^profile_name=Ultimate AI Cinema - $Profile[ \t]*$" -or
                $body -match "(?m)^# ULTIMATE-AI CINEMA SLOT $Profile ") {
                $marker = [regex]::Match($body, "(?s)^# ULTIMATE-AI CINEMA SLOT $Profile ([a-f0-9]{64})\n(.+?)\n*\z")
                if ($owned -ne 0 -or !$marker.Success -or
                    (Get-Digest $script:Utf8.GetBytes($marker.Groups[2].Value)) -ne $marker.Groups[1].Value) {
                    throw "Управляемый кино-слот slot_$number изменён или дублирован. Сохраните его перед заменой."
                }
                $owned = $number
            }
            continue
        }
        if ($body -match '(?m)^profile_name=Ultimate AI - ' -and $body -notmatch '(?m)^# ULTIMATE-AI SLOT ' -and !$Staging) {
            throw "Метка управляемого slot_$number отсутствует. Сохраните этот слот перед повторной установкой."
        }
        if ($body -match '(?m)^# ULTIMATE-AI SLOT ') {
            if ($owned -ne 0 -or $body -notmatch '(?s)^# ULTIMATE-AI SLOT ([a-f0-9]{64})\n(.+?)\n*\z') { throw 'Повреждена метка управляемого слота.' }
            if ((Get-Digest $script:Utf8.GetBytes($Matches[2])) -ne $Matches[1]) { throw "Управляемый slot_$number отредактирован. Сохраните его отдельно перед заменой." }
            $owned = $number
        }
    }
    $slot = $owned
    if ($slot -eq 0) {
        foreach ($n in 9..1) {
            if (!$slots.ContainsKey($n) -or $slots[$n].Groups['body'].Value.Trim() -in @('','profile_name=New Profile')) {
                $slot = $n
                break
            }
        }
    }
    if ($slot -eq 0 -and $Staging) { $slot = 9 }
    if ($slot -eq 0) { throw 'Все 9 слотов заняты. Для установки освободите один слот в Manager.' }
    $lines = @(if ($cinema) { "profile_name=Ultimate AI Cinema - $Profile" } else { "profile_name=Ultimate AI - $Profile" })
    foreach ($p in $Definition.settings.PSObject.Properties) {
        if ($p.Name -notmatch '^chain_[1-9][0-9]*_[a-zA-Z0-9_]+$' -or ([string]$p.Value) -match '[\r\n]') { throw "Недопустимый ключ цепочки: $($p.Name)" }
        $lines += "$($p.Name)=$($p.Value)"
    }
    $body = $lines -join "`n"
    $hash = Get-Digest $script:Utf8.GetBytes($body)
    $tag = if ($cinema) { "CINEMA SLOT $Profile" } else { 'SLOT' }
    $newSlot = "[slot_$slot]`n# ULTIMATE-AI $tag $hash`n$body`n"
    if ($slots.ContainsKey($slot)) {
        $s = $slots[$slot]
        $Text = $Text.Remove($s.Index,$s.Length).Insert($s.Index,$newSlot)
    } else {
        if ($cinema) {
            if (!$Text.EndsWith("`n")) { $Text += "`n" }
            $Text += $newSlot
        } else { $Text = $Text.TrimEnd("`n") + "`n" + $newSlot }
    }
    if ($cinema) { return [pscustomobject]@{ Slot=$slot; Text=$Text } }
    $g = @(Get-Sections $Text | Where-Object { $_.Groups['name'].Value -eq 'global' })[0]
    $globalText = Set-IniKey $g.Value 'default_slot' "$slot"
    # Optional native/off backend A/B belongs to isolated staging only.
    $extra = Get-Property $Definition 'globals'
    if ($extra) {
        if (!$Staging) { throw 'Вариант изменения глобального backend предназначен для изолированного бенчмарка.' }
        foreach ($p in $extra.PSObject.Properties) { $globalText = Set-IniKey $globalText $p.Name ([string]$p.Value) }
    }
    [pscustomobject]@{ Slot=$slot; Text=$Text.Remove($g.Index,$g.Length).Insert($g.Index,$globalText) }
}

function Remove-MpvBlock([string]$Text,[string]$Name) {
    $marker = "# ULTIMATE-AI $Name"
    if (!$Text.Contains($marker)) { return $Text }
    $rx = [regex]('(?ms)^' + $marker + ' BEGIN ([0-9a-f]{64})\n(.*?)\n' + $marker + ' END(?:\n|\z)')
    $found = $rx.Matches($Text)
    if ($found.Count -ne 1 -or [regex]::Matches($Text,[regex]::Escape($marker)).Count -ne 2) { throw "Повреждены границы блока $Name в mpv.conf." }
    if ((Get-Digest $script:Utf8.GetBytes($found[0].Groups[2].Value)) -ne $found[0].Groups[1].Value) {
        throw "Блок $Name в mpv.conf был отредактирован."
    }
    $rx.Replace($Text,'')
}

function New-MpvBlock([string]$Name,[string]$Body) {
    $hash = Get-Digest $script:Utf8.GetBytes($Body)
    "# ULTIMATE-AI $Name BEGIN $hash`n$Body`n# ULTIMATE-AI $Name END`n"
}

function Assert-CompatibleMpvConfig([string]$Text,[switch]$PreserveUserColor) {
    # The package removes only @aji. An unlabeled or differently named
    # animejanai filter would escape the source guard and could upscale HDR/UHD.
    $profiles = @($Text -split '(?m)(?=^[ \t]*\[)')
    for ($i = 0; $i -lt $profiles.Count; $i++) {
        $body = $profiles[$i]
        if ($i -gt 0 -and $body -notmatch '(?m)^[ \t]*profile-cond[ \t]*=') { continue }
        foreach ($line in $body -split "`n") {
            if ($line -match '^[ \t]*vf(?:-add|-append|-pre|-toggle)?[ \t]*=(.*)' -and
                $Matches[1] -match '(?:^|[,:"'' \t])animejanai(?:$|[,:"'' \t])' -and
                ($i -gt 0 -or $line -match '(?<!@aji:)(?:\b)animejanai(?:$|[,:"'' \t])')) {
                throw 'В mpv.conf найден второй фильтр AnimeJaNai вне управления пакетом. Отключите его автоматическое включение.'
            }
            if (!$PreserveUserColor -and ($line -match '^[ \t]*icc-profile[ \t]*=[ \t]*(?!["'']{2}(?:[ \t]*(?:[#;].*)?$))[^\s#;]+' -or
                $line -match '^[ \t]*icc-profile-auto(?:[ \t]*=[ \t]*(?:yes|true|1))?[ \t]*(?:[#;].*)?$')) {
                throw 'В mpv.conf задан ICC-профиль. Он может переопределять настройки HDR mpv. Проверьте его вручную перед установкой.'
            }
            if (!$PreserveUserColor -and $i -gt 0 -and $line -match '^[ \t]*(?:vo|target-colorspace-hint(?:-mode)?|target-prim|target-trc|target-peak|inverse-tone-mapping)[ \t]*=') {
                throw 'В mpv.conf есть автоматический профиль, меняющий параметры вывода или HDR. Отключите его перед установкой.'
            }
            if ($line -match '^[ \t]*include[ \t]*=' -and $line -notmatch '~~/mpv-animejanai\.conf') {
                Write-Warning 'Пользовательский include в mpv.conf. Проверьте действующие фильтры и цвет после запуска.'
            }
        }
    }
}

function Get-SdrFilePath([string]$Path) {
    if (!$Path) { return }
    if ($Path -match '^[A-Za-z][A-Za-z0-9+.-]*://|^[A-Za-z][A-Za-z0-9+.-]+:|::' -or (Test-NetworkPath $Path)) {
        throw 'Укажите путь к локальному видеофайлу.'
    }
    $absolute = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
    Assert-PlainPath $absolute
    if (![IO.File]::Exists($absolute)) { throw 'Локальный видеофайл отсутствует.' }
    [pscustomobject]@{Path=$absolute; Bytes=[IO.FileInfo]::new($absolute).Length}
}

function Assert-CinemaBackend([string]$AnimeText) {
    $global = @(Get-Sections $AnimeText | Where-Object { $_.Groups['name'].Value -eq 'global' })
    if ($global.Count -ne 1) { throw 'Ожидался один раздел [global] в animejanai.conf.' }
    $backend = [regex]::Matches($global[0].Value,'(?mi)^[ \t]*backend[ \t]*=[ \t]*([^\r\n]+)')
    if ($backend.Count -gt 1 -or ($backend.Count -eq 1 -and
        $backend[0].Groups[1].Value.Trim() -notin @('CUDA','CUDA-Native','TensorRT','TensorRT-RTX','TensorRT_RTX','TRT-RTX','TRTRTX'))) {
        throw 'Кино-сеанс требует установленную конфигурацию NVIDIA/CUDA. Общий backend остался прежним.'
    }
}

function New-MpvCondition($Limits, $ConfirmedSdr, [switch]$ForEnhancement) {
    $source = [IO.File]::ReadAllLines((Join-Path $script:Package 'scripts/sdr_guard.lua'), $script:Utf8)
    $policy = ($source | Where-Object { $_.Trim() -and !$_.TrimStart().StartsWith('--') } | ForEach-Object { $_.Trim() }) -join ' '
    $limitTable = 'nil'
    if ($Limits) {
        $fields = foreach ($key in @('minWidth','maxWidth','minHeight','maxHeight','minPixels','maxPixels','minFps','maxFps')) {
            $number = [double]$Limits.$key
            "$key=" + $number.ToString('R',[Globalization.CultureInfo]::InvariantCulture)
        }
        $limitTable = '{ ' + ($fields -join ', ') + ' }'
    }
    $confirmation = 'false'
    if ($ConfirmedSdr) {
        $path = $ConfirmedSdr.Path
        $accessor = "(p['path'] or '')"
        if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
            $path = $path.Replace('\','/')
            $accessor += ":gsub('\\','/')"
        }
        # Encode the path as Lua byte escapes, keeping config delimiters and
        # arbitrary Cyrillic file names out of the injected expression.
        $escaped = ($script:Utf8.GetBytes($path) | ForEach-Object { '\' + $_.ToString('000') }) -join ''
        $confirmation = "($accessor == '$escaped' and p['file-size'] == $($ConfirmedSdr.Bytes))"
    }
    $result = if ($ForEnhancement) { "(color == 'tagged-sdr' or color == 'confirmed-sdr')" } else { "decision == 'eligible'" }
    "(function() local evaluate = (function() $policy end)() local decision, color = evaluate(p['video-dec-params'], p['video-params'], p['track-list'], p['container-fps'], $limitTable, $confirmation) return $result end)()"
}

function Get-MpvWithoutCinema([string]$Text) {
    foreach ($name in @('CINEMA CinemaUltra','CINEMA CinemaBalanced','CINEMA SESSION')) {
        $Text = Remove-MpvBlock $Text $name
    }
    $Text
}

function Add-CinemaLegacyGuard([string]$Text) {
    $Text = Remove-MpvBlock $Text 'CINEMA SESSION'
    if (!(Get-MpvWithoutCinema $Text).Equals($Text) -and $Text.Contains('# ULTIMATE-AI PROFILES BEGIN ')) {
        # The final occurrence of a named section supplies its profile-cond.
        # Keep the previous package profile and options intact for normal sessions.
        $null = Remove-MpvBlock $Text 'PROFILES'
        $marker = [regex]::Match($Text,'(?ms)^# ULTIMATE-AI PROFILES BEGIN [a-f0-9]{64}\n(.*?)\n# ULTIMATE-AI PROFILES END')
        $legacy = [regex]::Match($marker.Groups[1].Value,'(?m)^\[ultimate-ai-restore\]\nprofile-cond=(.+)$')
        if ($legacy.Success) {
            $selector = "(p['options/script-opts'] or {})['ultimate-ai-cinema']"
            $gate = "($selector ~= 'CinemaUltra' and $selector ~= 'CinemaBalanced')"
            $Text += New-MpvBlock 'CINEMA SESSION' "[ultimate-ai-restore]`nprofile-cond=$gate and ($($legacy.Groups[1].Value))"
        }
    }
    $Text
}

function Get-CinemaSessionOptions($Definition) {
    $options = [ordered]@{}
    $cinemaOptions = Get-Property $Definition 'cinemaSessionOptions'
    if ($cinemaOptions) {
        foreach ($option in $cinemaOptions.PSObject.Properties) {
            if ($option.Name -notin @('deband','target-peak') -or
                [string]$option.Value -notmatch '^(?:yes|no|\d+)$') {
                throw "Недопустимый параметр кино-сеанса: $($option.Name)."
            }
            $options[$option.Name] = $option.Value
        }
    }
    $options
}

function New-CinemaMpvPlan([string]$Text,$Definition,[string]$Profile,[int]$Slot,$ConfirmedSdr) {
    $unmanaged = Get-MpvWithoutCinema $Text
    Assert-CompatibleMpvConfig (Remove-MpvBlock (Remove-MpvBlock $unmanaged 'COLOR') 'PROFILES') -PreserveUserColor
    $name = "CINEMA $Profile"
    $launch = $Definition.cinemaMpvProfile
    if ($launch -notmatch '^ultimate-ai-cinema-(?:ultra|balanced)$') { throw 'Недопустимое имя кино-профиля mpv.' }
    if ($unmanaged -match "(?m)^[ \t]*\[[ \t]*$launch(?:-active)?[ \t]*\]") { throw "Профиль mpv уже существует: $launch" }
    $selector = "(p['options/script-opts'] or {})['ultimate-ai-cinema'] == '$Profile'"
    $guard = New-MpvCondition $Definition.eligibility $ConfirmedSdr
    $activation = $Definition.mpvProfiles.Replace('__SLOT__',"$Slot").Replace('__GUARD__',"($selector) and ($guard)")
    $settings = Get-CinemaSessionOptions $Definition
    $lines = @("[$launch]", "script-opts-append=ultimate-ai-cinema=$Profile", 'vf-remove=@aji', 'hwdec=nvdec')
    $lines += @(foreach ($key in $settings.Keys) { "$key=$($settings[$key])" })
    $body = ($lines -join "`n") + "`n" + $activation
    $without = Remove-MpvBlock $Text $name
    $block = New-MpvBlock $name $body
    if ($Text.Length -ne $without.Length) {
        $start = $Text.IndexOf("# ULTIMATE-AI $name BEGIN ", [StringComparison]::Ordinal)
        $Text = $Text.Remove($start,$Text.Length - $without.Length).Insert($start,$block)
    } else {
        if (!$Text.EndsWith("`n")) { $Text += "`n" }
        $Text += $block
    }
    [pscustomobject]@{ Text=(Add-CinemaLegacyGuard $Text); Overlay=$body; SessionProfile=$launch }
}

function New-MpvPlan([string]$Text,$Definition,$Color,[int]$Slot,$ConfirmedSdr,[switch]$Staging) {
    $Text = Remove-MpvBlock (Remove-MpvBlock $Text 'COLOR') 'PROFILES'
    if (!$Staging) { Assert-CompatibleMpvConfig (Get-MpvWithoutCinema $Text) }
    $opts = [ordered]@{}
    $conditional = @()
    foreach ($d in @($Definition,$Color)) {
        foreach ($p in $d.mpv.PSObject.Properties) {
            if ($p.Name -notmatch '^[a-zA-Z0-9_-]+$' -or ([string]$p.Value) -match '[\r\n]') { throw "Некорректная опция mpv: $($p.Name)" }
            $opts[$p.Name] = $p.Value
        }
        $raw = Get-Property $d 'mpvProfiles'
        if ($raw) {
            $enhanced = $null -ne (Get-Property $d 'enhancedOptions')
            $guard = New-MpvCondition (Get-Property $d 'eligibility') $ConfirmedSdr -ForEnhancement:$enhanced
            $conditional += $raw.Trim().Replace('__SLOT__',"$Slot").Replace('__GUARD__',$guard)
        }
    }
    $options = @(foreach ($key in $opts.Keys) { "$key=$($opts[$key])" }) -join "`n"
    $body = $conditional -join "`n"
    # Insert in global scope, after user global options, before their first named profile.
    $first = [regex]::Match($Text,'(?m)^[ \t]*\[[^\n]+\]')
    $pos = $Text.Length
    if ($first.Success) { $pos = $first.Index }
    $head = $Text.Substring(0,$pos)
    if ($head.Length -gt 0 -and !$head.EndsWith("`n")) { $head += "`n" }
    $Text = $head + (New-MpvBlock 'COLOR' $options) + $Text.Substring($pos)
    if ($body) {
        foreach ($m in [regex]::Matches($body,'(?m)^\[([^\]\n]+)\]')) {
            if ($Text -match ('(?m)^[ \t]*\[[ \t]*'+[regex]::Escape($m.Groups[1].Value)+'[ \t]*\]')) { throw "Профиль mpv уже существует: $($m.Groups[1].Value)" }
        }
        if (!$Text.EndsWith("`n")) { $Text += "`n" }
        $Text += New-MpvBlock 'PROFILES' $body
    }
    [pscustomobject]@{ Text=(Add-CinemaLegacyGuard $Text); Overlay=("$options`n$body").TrimEnd()+"`n" }
}

function Get-PlayerProfilePlan {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$PlayerRoot,[Parameter(Mandatory)][string]$Profile,[string]$ColorMode,[string]$ConfirmSdrPath,[switch]$Staging)
    $root = Get-InstallPath $PlayerRoot
    foreach ($relative in @('version.txt','animejanai/inference/aji.dll','portable_config/mpv-animejanai.conf','portable_config/scripts/animejanai_backend.lua') + @($script:Files.Values)) {
        $path = Join-Path $root $relative
        Assert-PlainPath $path
        if (![IO.File]::Exists($path)) { throw "Отсутствует файл установки: $relative" }
    }
    $executables = @('mpvnet.exe', 'mpv.exe') | ForEach-Object { Join-Path $root $_ } | Where-Object { [IO.File]::Exists($_) }
    if (!$executables) { throw 'В каталоге установки отсутствует исполняемый файл mpv.' }
    foreach ($exe in $executables) { Assert-PlainPath $exe }
    $version = [IO.File]::ReadAllText((Join-Path $root 'version.txt')).Trim()
    if ($version -ne '3.13.0') { throw "Поддерживается mpv-AnimeJaNai 3.13.0. Обнаружена версия: $version" }
    $manifest = Join-Path $root 'manifest.json'
    Assert-PlainPath $manifest
    if ([IO.File]::Exists($manifest) -and (([IO.File]::ReadAllText($manifest) | ConvertFrom-Json).package_version -ne $version)) { throw 'manifest.json и version.txt сообщают разные версии.' }
    $profileCatalog = Read-PackageJson 'profiles/catalog.json'
    $entry = $profileCatalog.PSObject.Properties[$Profile]
    if ($null -eq $entry) { throw "Неизвестный профиль: $Profile" }
    $Profile = $entry.Name
    $def = $entry.Value
    if (Get-Property $def 'archived') { throw 'Этот кино-профиль сохранён в каталоге для истории. Выберите CinemaBalanced.' }
    if ((Get-Property $def 'stagingOnly') -and !$Staging) { throw 'Этот профиль доступен только в изолированном бенчмарке.' }
    if (!$ColorMode) { $ColorMode = $def.defaultColorMode }
    $color = Get-Property (Read-PackageJson 'profiles/colors.json') $ColorMode
    $cinema = [bool](Get-Property $def 'preserveUserColor')
    if ($null -eq $color -or ($cinema -and $ColorMode -ne 'InstalledColor') -or
        ($ColorMode -eq 'InstalledColor' -and !$cinema -and !($Staging -and $Profile -eq 'Original')) -or
        ($ColorMode -eq 'NativeHDR' -and $Profile -ne 'Native4KHDR') -or ($Profile -eq 'Native4KHDR' -and $ColorMode -eq 'EnhancedSDR')) { throw "Несовместимый цветовой режим: $ColorMode" }
    $nativeLibrary = $null
    if (Get-Property $def 'requireNativeCuda') {
        $nativeLibrary = Join-Path $root 'animejanai/inference/aji_cuda.dll'
        Assert-PlainPath $nativeLibrary
        if (![IO.File]::Exists($nativeLibrary)) { throw 'Отсутствует штатный aji_cuda.dll из ядра mpv-AnimeJaNai 3.13.0.' }
    }
    $models = @(Get-ModelsInfo $root $def)
    $animeFile = Get-TextFile (Join-Path $root $script:Files['animejanai.conf'])
    $mpvFile = Get-TextFile (Join-Path $root $script:Files['mpv.conf'])
    if ($cinema -and !$Staging) { Assert-CinemaBackend $animeFile.Text }
    $anime = New-SlotPlan $animeFile.Text $def $Profile -Staging:$Staging
    if (!$cinema -and $animeFile.Bom -and $anime.Text.StartsWith('[')) { $anime.Text = "`n" + $anime.Text }
    $confirmed = Get-SdrFilePath $ConfirmSdrPath
    $mpv = if ($cinema -and !$Staging) {
        New-CinemaMpvPlan $mpvFile.Text $def $Profile $anime.Slot $confirmed
    } elseif ($cinema -or $ColorMode -eq 'InstalledColor') {
        [pscustomobject]@{Text=$mpvFile.Text; Overlay=''}
    } else {
        New-MpvPlan $mpvFile.Text $def $color $anime.Slot $confirmed -Staging:$Staging
    }
    [pscustomobject]@{
        PlayerRoot=$root; Profile=$Profile; ColorMode=$ColorMode; Slot=$anime.Slot; Version=$version
        Models=$models; Components=(Get-ComponentInfo $root); Definition=$def; Color=$color
        AnimeText=$anime.Text; MpvText=$mpv.Text; MpvOverlay=$mpv.Overlay; OriginalMpvText=$mpvFile.Text
        NativeLibrary=$nativeLibrary; SessionProfile=(Get-Property $mpv 'SessionProfile')
        CinemaOptions=(Get-CinemaSessionOptions $def)
        Before=@{'animejanai.conf'=$animeFile.Hash; 'mpv.conf'=$mpvFile.Hash}
        Bytes=@{'animejanai.conf'=(ConvertTo-FileBytes $animeFile $anime.Text); 'mpv.conf'=(ConvertTo-FileBytes $mpvFile $mpv.Text)}
    }
}

function Get-StateDirectory([string]$Root) {
    $state = Join-Path $Root '.ultimate-ai'
    Assert-PlainPath $state
    $state
}

function Assert-PlayerClosed([string]$Root) {
    if ($env:OS -ne 'Windows_NT') { return }
    $prefix = $Root.TrimEnd('\') + '\'
    $processes = Get-Process -Name mpv,mpvnet,AnimeJaNaiManager,AnimeJaNaiUpdater -ErrorAction SilentlyContinue
    foreach ($process in $processes) {
        $path = $process.Path
        if (!$path -or $path.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) {
            throw "Закройте $($process.ProcessName) перед изменением файлов установки."
        }
    }
}

function Enter-InstallLock([string]$Root) {
    $state = Get-StateDirectory $Root
    [void][IO.Directory]::CreateDirectory($state)
    $lock = Join-Path $state 'write.lock'
    Assert-PlainPath $lock
    try {
        [IO.File]::Open($lock,[IO.FileMode]::OpenOrCreate,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    } catch [IO.IOException] {
        throw 'Каталог занят другой операцией установки или отката. Повторите после её завершения.'
    }
}

function Write-NewFile([string]$Path,[byte[]]$Bytes) {
    $handle = [IO.FileStream]::new($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,
        [IO.FileShare]::None,4096,[IO.FileOptions]::WriteThrough)
    try {
        $handle.Write($Bytes,0,$Bytes.Length)
        $handle.Flush($true)
    } finally { $handle.Dispose() }
}

function Write-Marker([string]$Directory,[string]$Name) {
    $target = Join-Path $Directory $Name
    Assert-PlainPath $target
    if ([IO.File]::Exists($target)) { throw "Состояние транзакции изменилось: $Name" }
    Write-NewFile $target ([byte[]]@())
}

function Get-ExactBytes([string]$Path,[string[]]$AllowedHashes) {
    Assert-PlainPath $Path
    $bytes = [IO.File]::ReadAllBytes($Path)
    if ((Get-Digest $bytes) -cnotin $AllowedHashes) {
        throw "Контрольная сумма отличается: $Path. Проверьте ручные изменения и резервную копию."
    }
    ,$bytes
}

function Set-ConfigBytes([string]$Path,[byte[]]$Bytes,[string]$ExpectedHash) {
    $directory = [IO.Path]::GetDirectoryName($Path)
    $suffix = [Guid]::NewGuid().ToString('N')
    $temp = Join-Path $directory ".ultimate-ai-${suffix}.tmp"
    try {
        Write-NewFile $temp $Bytes
        $null = Get-ExactBytes $Path @($ExpectedHash)
        # Atomic replacement within one directory. File.Replace also keeps the
        # destination permissions on Windows.
        [IO.File]::Replace($temp,$Path,[NullString]::Value)
        $null = Get-ExactBytes $Path @((Get-Digest $Bytes))
    } finally {
        if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) }
    }
}

function Get-Transactions([string]$Root) {
    $dir = Join-Path (Get-StateDirectory $Root) 'transactions'
    Assert-PlainPath $dir
    if (![IO.Directory]::Exists($dir)) { return }
    foreach ($item in Get-ChildItem -LiteralPath $dir -Directory -Force | Sort-Object Name -Descending) {
        if ($item.Name -notmatch '^[0-9]{12}-[0-9a-f]{8}$') { continue }
        Assert-PlainPath $item.FullName
        $complete = Join-Path $item.FullName 'complete'
        $rolledBack = Join-Path $item.FullName 'rolled-back'
        Assert-PlainPath $complete
        Assert-PlainPath $rolledBack
        [pscustomobject]@{
            Id=$item.Name
            Directory=$item.FullName
            Complete=[IO.File]::Exists($complete)
            RolledBack=[IO.File]::Exists($rolledBack)
        }
    }
}

function New-Transaction($Plan) {
    $root = $Plan.PlayerRoot
    $previous = @(Get-Transactions $root)
    $counter = 1L
    if ($previous.Count) { $counter += [long]$previous[0].Id.Substring(0,12) }
    $id = '{0:D12}-{1}' -f $counter,[Guid]::NewGuid().ToString('N').Substring(0,8)
    $dir = Join-Path (Get-StateDirectory $root) 'transactions'
    [void][IO.Directory]::CreateDirectory($dir)
    $stage = Join-Path $dir ".stage-$id"
    $published = Join-Path $dir $id
    [void][IO.Directory]::CreateDirectory($stage)
    $entries = [ordered]@{}
    try {
        foreach ($name in $script:Files.Keys) {
            $source = Join-Path $root $script:Files[$name]
            $original = Get-ExactBytes $source @($Plan.Before[$name])
            Write-NewFile (Join-Path $stage "$name.bak") $original
            $entries[$name] = [ordered]@{ before=$Plan.Before[$name]; after=(Get-Digest $Plan.Bytes[$name]) }
        }
        $record = [ordered]@{
            schemaVersion=1; id=$id; createdUtc=[DateTime]::UtcNow.ToString('o')
            profile=$Plan.Profile; colorMode=$Plan.ColorMode; models=$Plan.Models
            files=$entries
        }
        Write-NewFile (Join-Path $stage 'journal.json') $script:Utf8.GetBytes(($record | ConvertTo-Json -Depth 8))
        # Nothing in the installation changes until both backups and their
        # manifest are visible together at the journal path.
        [IO.Directory]::Move($stage,$published)
    } finally {
        if ([IO.Directory]::Exists($stage)) {
            foreach ($name in @('journal.json','animejanai.conf.bak','mpv.conf.bak')) {
                [IO.File]::Delete((Join-Path $stage $name))
            }
            [IO.Directory]::Delete($stage)
        }
    }
    [pscustomobject]@{Id=$id; Directory=$published; Complete=$false; RolledBack=$false}
}

function Get-RestorePlan([string]$Root,$Transaction) {
    $journal = Join-Path $Transaction.Directory 'journal.json'
    Assert-PlainPath $journal
    $data = [IO.File]::ReadAllText($journal,$script:Utf8) | ConvertFrom-Json
    if ((Get-Property $data 'schemaVersion') -ne 1 -or (Get-Property $data 'id') -cne $Transaction.Id) {
        throw 'Некорректный журнал резервной копии.'
    }
    foreach ($name in $script:Files.Keys) {
        $entry = Get-Property $data.files $name
        if (!$entry -or $entry.before -cnotmatch '^[a-f0-9]{64}$' -or $entry.after -cnotmatch '^[a-f0-9]{64}$') {
            throw "В журнале отсутствует контрольная сумма: $name"
        }
        $path = Join-Path $Root $script:Files[$name]
        $backup = Get-ExactBytes (Join-Path $Transaction.Directory "$name.bak") @($entry.before)
        $current = Get-ExactBytes $path @($entry.before,$entry.after)
        [pscustomobject]@{ Path=$path; Bytes=$backup; Before=$entry.before; Current=(Get-Digest $current) }
    }
}

function Restore-Transaction([string]$Root,$Transaction,[switch]$Apply) {
    # Validate both backups and both live files before the first replacement.
    $plan = @(Get-RestorePlan $Root $Transaction)
    if (!$Apply) { return }
    foreach ($item in $plan) {
        if ($item.Current -cne $item.Before) { Set-ConfigBytes $item.Path $item.Bytes $item.Current }
    }
    foreach ($item in $plan) { $null = Get-ExactBytes $item.Path @($item.Before) }
    Write-Marker $Transaction.Directory 'rolled-back'
}

function Invoke-ProfileInstall {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$PlayerRoot,[Parameter(Mandatory)][string]$Profile,[string]$ColorMode,[string]$ConfirmSdrPath,[switch]$Apply)
    $plan = Get-PlayerProfilePlan -PlayerRoot $PlayerRoot -Profile $Profile -ColorMode $ColorMode -ConfirmSdrPath $ConfirmSdrPath
    Write-Host ("Плеер {0}. Профиль {1}, цвет {2}, слот {3}." -f $plan.Version,$plan.Profile,$plan.ColorMode,$plan.Slot)
    if ($plan.SessionProfile) {
        Write-Host ("Запуск: Play-Cinema.ps1 -Profile {0} -VideoPath <файл>. Используется штатный aji_cuda.dll." -f $plan.Profile)
        $session = @($plan.CinemaOptions.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })
        Write-Host ("Параметры кино-сеанса " + ($session -join ', '))
    } else {
        Write-Host ("TensorRT runtime: {0}. Файлы сборщика: {1}. trtexec в inference: {2}." -f $plan.Components.TensorRTRuntime,$plan.Components.TensorRTBuilderFiles,$plan.Components.Trtexec)
    }
    foreach ($model in $plan.Models) { Write-Host ("Модель {0}  SHA-256 {1}" -f $model.File,$model.SHA256) }
    if ($ConfirmSdrPath) { Write-Host 'Добавлено подтверждение SDR для одного локального пути. Защита при признаках HDR действует.' }
    if (!$Apply) {
        Write-Host 'Dry Run. Для применения используйте -Apply.'
        return
    }
    $root = $plan.PlayerRoot
    Assert-PlayerClosed $root
    $lock = Enter-InstallLock $root
    try {
        $incomplete = @(Get-Transactions $root | Where-Object { !$_.Complete -and !$_.RolledBack })
        if ($incomplete.Count) { throw "Незавершённая транзакция $($incomplete[0].Id). Запустите Rollback.ps1 -Apply." }
        # Read the current plans again after acquiring the lock. Concurrent
        # package operations may have changed the default and the free slot.
        $plan = Get-PlayerProfilePlan -PlayerRoot $root -Profile $Profile -ColorMode $ColorMode -ConfirmSdrPath $ConfirmSdrPath
        $change = @($script:Files.Keys | Where-Object { $plan.Before[$_] -cne (Get-Digest $plan.Bytes[$_]) })
        if (!$change.Count) {
            Write-Host 'Настройки уже применены.'
            return
        }
        $transaction = New-Transaction $plan
        Write-Host "Создана резервная копия $($transaction.Id)."
        try {
            Assert-PlayerClosed $root
            foreach ($name in $change) {
                Set-ConfigBytes (Join-Path $root $script:Files[$name]) $plan.Bytes[$name] $plan.Before[$name]
            }
            foreach ($name in $script:Files.Keys) {
                $null = Get-ExactBytes (Join-Path $root $script:Files[$name]) @((Get-Digest $plan.Bytes[$name]))
            }
            Write-Marker $transaction.Directory 'complete'
            Write-Host ("Профиль применён. Проверен SHA-256 обоих файлов. ID {0}." -f $transaction.Id)
        } catch {
            $failure = $_
            try {
                # A failed marker write may leave the marker behind. Both live
                # files still have to match the verified transaction hashes.
                Restore-Transaction $root $transaction -Apply
                Write-Warning 'После сбоя исходные настройки восстановлены.'
            } catch {
                Write-Warning "Автоматическое восстановление не завершилось. Резервная копия $($transaction.Id). $($_.Exception.Message)"
            }
            throw $failure
        }
    } finally { $lock.Dispose() }
}

function Invoke-ProfileRollback {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$PlayerRoot,[string]$Id,[switch]$Apply)
    $root = Get-InstallPath $PlayerRoot
    $lock = $null
    try {
        if ($Apply) {
            Assert-PlayerClosed $root
            $lock = Enter-InstallLock $root
        }
        $transactions = @(Get-Transactions $root)
        $active = @($transactions | Where-Object { !$_.RolledBack })
        if ($Id) {
            $requested = @($transactions | Where-Object { $_.Id -ceq $Id })
            if (!$requested.Count) { throw 'Указанная резервная копия не найдена.' }
            if ($requested[0].RolledBack) {
                Write-Host "Откат $Id уже выполнен."
                return
            }
            if ($active[0].Id -cne $Id) { throw "Сначала восстановите более новую транзакцию $($active[0].Id)." }
        }
        if (!$active.Count) {
            Write-Host 'Активных резервных копий нет.'
            return
        }
        $transaction = $active[0]
        Restore-Transaction $root $transaction -Apply:$Apply
        if ($Apply) {
            Write-Host "Откат $($transaction.Id) выполнен. Проверен SHA-256 обоих исходных файлов."
        } else {
            Write-Host "Dry Run. Резервная копия и текущие файлы проверены. ID $($transaction.Id). Для отката используйте -Apply."
        }
    } finally {
        if ($null -ne $lock) { $lock.Dispose() }
    }
}

function Get-CinemaLaunchPlan([string]$PlayerRoot,[string]$Profile,[string]$VideoPath) {
    $plan = Get-PlayerProfilePlan -PlayerRoot $PlayerRoot -Profile $Profile -Staging
    $Profile = $plan.Profile
    $root = $plan.PlayerRoot
    if (@(Get-Transactions $root | Where-Object { !$_.Complete -and !$_.RolledBack }).Count) {
        throw 'Найдена незавершённая транзакция. Проверьте её через Rollback.ps1.'
    }
    $mpv = $plan.OriginalMpvText
    if ((Remove-MpvBlock $mpv "CINEMA $Profile") -ceq $mpv) {
        throw "Сначала примените Install.ps1 -Profile $Profile -Apply."
    }
    if ((Add-CinemaLegacyGuard $mpv) -cne $mpv) { throw 'Условие совместимости со старым кино-сеансом изменилось. Проверьте план установки.' }
    $owner = [regex]::Match($mpv,"(?ms)^# ULTIMATE-AI CINEMA $Profile BEGIN [a-f0-9]{64}\n(.*?)\n# ULTIMATE-AI CINEMA $Profile END")
    if ($owner.Groups[1].Value -notmatch "(?m)^vf-add=@ultimate-ai-cinema:animejanai:[^\n]+:slot=$($plan.Slot)$" -or
        (Get-Digest $plan.Bytes['animejanai.conf']) -cne $plan.Before['animejanai.conf']) {
        throw 'Кино-слот отличается от текущей версии пакета. Проверьте Dry Run перед применением профиля.'
    }
    Assert-CinemaBackend $plan.AnimeText
    $media = Get-SdrFilePath $VideoPath
    if (!$media) { throw 'Укажите существующий локальный видеофайл.' }
    $app = Join-Path $root 'mpvnet.exe'
    $arguments = @()
    if ([IO.File]::Exists($app)) { $arguments += '--process-instance=multi','--auto-load-folder=no' }
    else { $app = Join-Path $root 'mpv.exe' }
    Assert-PlainPath $app
    if (![IO.File]::Exists($app)) { throw 'В каталоге установки отсутствует mpv.net или mpv.exe.' }
    # mpv.net processes --profile before it has loaded named config profiles.
    # Apply its supported per-session list operations instead.
    $config = Join-Path $root 'portable_config'
    $arguments += "--config-dir=$config","--script-opts-append=ultimate-ai-cinema=$Profile",'--vf-remove=@aji','--hwdec=nvdec'
    $arguments += @(foreach ($key in $plan.CinemaOptions.Keys) { "--$key=$($plan.CinemaOptions[$key])" })
    $arguments += '--',$media.Path
    [pscustomobject]@{ Root=$root; Config=$config; App=$app; Arguments=$arguments; Profile=$Profile }
}

function Invoke-CinemaPlayback {
    [CmdletBinding()]
    param([string]$PlayerRoot,[ValidateSet('CinemaBalanced')][string]$Profile,[string]$VideoPath)
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Для запуска кино-сеанса нужен Windows.' }
    $launch = Get-CinemaLaunchPlan $PlayerRoot $Profile $VideoPath
    $info = [Diagnostics.ProcessStartInfo]::new($launch.App)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $launch.Root
    $info.Environment['MPVNET_HOME'] = $launch.Config
    $info.Environment['MPV_HOME'] = $launch.Config
    foreach ($arg in $launch.Arguments) { $info.ArgumentList.Add($arg) }
    $started = [Diagnostics.Process]::Start($info)
    try { Write-Host ("{0}. Процесс {1}." -f $launch.Profile,$started.Id) }
    finally { $started.Dispose() }
}

Export-ModuleMember -Function Get-PlayerProfilePlan,Invoke-ProfileInstall,Invoke-ProfileRollback,Invoke-CinemaPlayback
