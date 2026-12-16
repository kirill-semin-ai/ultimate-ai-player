# Подписанные выпуски и проверка обновления

Лаунчер проверяет публичные выпуски GitHub по HTTPS через API и резервные адреса GitHub Releases. Стабильный канал принимает опубликованные выпуски с тегом `vX.Y.Z`. Тестовый канал принимает опубликованные предварительные выпуски `vX.Y.Z-test.N`. [Официальный репозиторий](https://github.com/kirill-semin-ai/ultimate-ai-player)

**Статус публикации:** [v0.4.1](https://github.com/kirill-semin-ai/ultimate-ai-player/releases/tag/v0.4.1) — уже опубликованный неизменяемый предварительный выпуск для ручной установки; стабильный канал остаётся на 0.4.0. Текст ниже описывает процедуру подготовки будущих выпусков и проверки механизма обновления. Не перепубликуйте v0.4.1 и не перемещайте его тег для исправления документации.

## Ручное обновление существующей установки

Для перехода с 0.3.0, которая проверяет обновления в прежнем репозитории, используйте официальный `Ultimate-AI-Player-0.4.1-Setup-win-x64.exe`. Закройте лаунчер, запустите EXE и укажите прежнюю папку установки. Используйте прежний ярлык и проверьте версию, настройки и очередь. По умолчанию лаунчер установлен в `%LOCALAPPDATA%\Programs\UltimateAIPlayer`.

При штатной установке регистрация браузерного хоста не включается. Для перехода с существующей версии 0.4.0 на опубликованный Pre-release 0.4.1 используйте ручную установку официального EXE. Встроенное подписанное обновление предназначено для подходящих выпусков соответствующего канала. Установка и откат меняют файлы приложения в журналируемой транзакции. Настройки, история, очередь и позиции хранятся отдельно. [Руководство пользователя](SETUP.md)

## Постоянный ключ владельца

Для 0.4.1 используйте постоянный ключ, которым подписан выпуск 0.4.0. Инструкция генерации ниже предназначена для первичной настройки.

Создайте ключ **на своём компьютере** в отдельной защищённой папке на локальном зашифрованном носителе. Windows и GitHub Actions должны видеть один и тот же открытый ключ. Подписывающий скрипт принимает закрытый ключ ECDSA NIST P-256 в формате PEM. Пример ниже ограничивает доступ к новой папке текущим пользователем Windows.

```powershell
$keyDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'UltimateAIPlayer-Release-Key'
if (Test-Path -LiteralPath $keyDirectory) { throw 'Выберите новую защищённую папку для ключа.' }
$null = New-Item -ItemType Directory -Path $keyDirectory
$currentIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
try { $grant = '*{0}:(OI)(CI)F' -f $currentIdentity.User.Value }
finally { $currentIdentity.Dispose() }
& icacls.exe $keyDirectory '/grant:r' $grant '/inheritance:r'
if ($LASTEXITCODE -ne 0) { throw 'Не удалось ограничить доступ к папке ключа.' }
$privateFile = Join-Path $keyDirectory 'release-private.pem'
$publicFile = Join-Path $keyDirectory 'release-public-spki.base64'
```

Выберите **один** из способов генерации.

**PowerShell 7.4 и новее**

```powershell
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    [IO.File]::WriteAllText($privateFile, $key.ExportPkcs8PrivateKeyPem())
    [IO.File]::WriteAllText($publicFile, [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()))
}
finally { $key.Dispose() }
```

**OpenSSL на Windows, из PowerShell**

```powershell
$publicDer = Join-Path $keyDirectory 'release-public-spki.der'
& openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out $privateFile
if ($LASTEXITCODE -ne 0) { throw 'OpenSSL не создал ключ P-256.' }
& openssl pkey -in $privateFile -pubout -outform DER -out $publicDer
if ($LASTEXITCODE -ne 0) { throw 'OpenSSL не экспортировал открытый SPKI.' }
[IO.File]::WriteAllText($publicFile, [Convert]::ToBase64String([IO.File]::ReadAllBytes($publicDer)))
```

`release-public-spki.base64` содержит только открытый ключ. `release-private.pem` содержит закрытый ключ. Сделайте защищённую резервную копию закрытого ключа. Открывайте PEM только локально для заполнения секрета среды публикации. Держите PEM вне рабочего дерева Git, облачных рабочих сред, журналов и файлов релиза.

## Настройки GitHub и черновик выпуска

1. В новом репозитории откройте **Settings → Secrets and variables → Actions → Variables**. В **repository variable** `UAI_RELEASE_PUBLIC_KEY` должна быть одна строка из `release-public-spki.base64` существующего ключа. Сверьте отпечаток SPKI SHA-256 с сообщением `Package release pin SHA-256` в журнале Windows CI.
2. Откройте **Settings → Environments → public-release**. Проверьте, что развёртывания разрешены только из `main`. Защитите `main` от неавторизованных изменений. Если план GitHub позволяет, настройте **Required reviewers**, запрет самостоятельного одобрения и выключите **Allow administrators to bypass configured protection rules**. Если нужные правила недоступны, используйте локальную подпись по инструкции ниже и храните закрытый ключ на своём компьютере.
3. В **Environment secrets** среды `public-release` добавьте `UAI_RELEASE_SIGNING_KEY`. Значение — весь PEM из `release-private.pem`, включая начальную и конечную строки. Секрет среды нужен только шагу подписи. Сборка и проверки работают отдельно с открытым ключом и правом чтения.
4. После проверки [аудита публикации](../PUBLIC_RELEASE_AUDIT.md) дождитесь успешного прогона **Windows x64 launcher** для текущего коммита `main`. В **Actions → Prepare signed GitHub release → Run workflow** выберите `main`, укажите `version` равным `0.4.1` и введите `PREPARE DRAFT` в поле `confirm`. Если настроено обязательное одобрение, проверяющий одобряет задание среды `public-release`. Откройте черновик `v0.4.1` и проверьте его коммит, установочный EXE, ZIP, `SHA256SUMS.txt` и `Ultimate-AI-Player-0.4.1-win-x64.zip.release.json`. Публикацию выполняет владелец отдельным действием. При наличии настройки включите неизменяемые релизы до первой публикации.

Файл `<archive>.release.json` содержит подпись ECDSA P-256 с SHA-256 для идентификатора репозитория, версии, архитектуры, имени архива, его SHA-256 и commit. При установке лаунчер также сверяет файловый манифест. `SHA256SUMS.txt` удобен для сверки скачивания, а происхождение пакета подтверждает подпись с закреплённым открытым ключом.

Сборка без закреплённого ключа сохраняет ручную установку и показывает, что установка из интерфейса недоступна. Для проверки автообновления используйте установленную сборку с постоянным открытым ключом. При ротации ключа распространяйте новую доверенную сборку для ручной установки и публикуйте следующие пакеты с её ключом.

## Черновик с локальной подписью

Этот вариант сохраняет закрытый ключ исключительно на компьютере владельца. Из успешного Windows CI на текущем коммите `main` возьмите ZIP, `SHA256SUMS.txt` и остальные файлы артефакта. Сравните SHA-256 ZIP с журналом и каталогом контрольных сумм. Отпечаток закреплённого ключа в том же журнале должен совпасть с отпечатком вашего открытого SPKI. В примере `$publicFile` и `$privateFile` уже указывают на существующие файлы, а `$assets` — на папку с артефактом.

```powershell
$archive = Join-Path $assets 'Ultimate-AI-Player-0.4.1-win-x64.zip'
$revision = (git rev-parse HEAD).Trim()
$env:UAI_RELEASE_PUBLIC_KEY = [IO.File]::ReadAllText($publicFile).Trim()
try {
    $env:UAI_RELEASE_SIGNING_KEY = [IO.File]::ReadAllText($privateFile)
    .\launcher\Installer\Sign-Release.ps1 -Archive $archive -Version '0.4.1' -Revision $revision
} finally {
    Remove-Item Env:UAI_RELEASE_SIGNING_KEY -ErrorAction SilentlyContinue
}
$proof = Get-Item -LiteralPath "${archive}.release.json"
"$((Get-FileHash -LiteralPath $proof.FullName).Hash.ToLowerInvariant())  $($proof.Name)" |
    Add-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt')
```

Запускайте команды из проверенной копии того же коммита. В GitHub выберите **Releases → Draft a new release**. Укажите новый тег `v0.4.1` и проверенный коммит как цель, загрузите файлы артефакта вместе с подписью и сохраните черновик через **Save draft**.

## Графический установщик

`Build-GuiSetup.ps1 -Version 0.4.1` берёт готовый пакет лаунчера, встраивает его в самостоятельный `Ultimate-AI-Player-0.4.1-Setup-win-x64.exe` и добавляет SHA-256 EXE в `SHA256SUMS.txt`. Для установки пользователь запускает один EXE. Архив `Ultimate-AI-Player-0.4.1-win-x64.zip` с подписанным `.release.json` предназначен для встроенного обновления. ECDSA проверяет пакет обновления, а подпись издателя EXE определяется отдельно через Authenticode. [Установка для пользователя](SETUP.md)

## Проверка обновления и отката

Ниже — сценарий проверки перехода на 0.4.1 **как на стабильный выпуск в контролируемой тестовой среде**. Для опубликованного Pre-release стабильный канал не должен предлагать 0.4.1; используйте ручную установку официального EXE. Проверка подписанного локального ZIP описана отдельно ниже.

1. В 0.4.0 откройте **Обновления** и оставьте стабильный канал. Нажмите **Проверить обновления**, затем **Скачать обновление**. При HTTP 403 с исчерпанной квотой или HTTP 429 лаунчер использует официальный `/releases/latest` и проверяет адрес перенаправления, ZIP и файл подписи.
2. Закончите воспроизведение, выберите **Установить и перезапустить…** и проверьте версию 0.4.1, ярлык, настройки, историю, очередь и прогресс. После обновления существующей установки приветствие автоматически не открывается.
3. Закончите воспроизведение и выберите **Вернуть предыдущую версию…**. Проверьте, что восстановились 0.4.0 и доступ к прежним данным.

Если релиз находится в черновике или нужно проверить скачанный пакет без интернета, положите официальный ZIP и его подписанный `<имя ZIP>.release.json` в одну папку. Выберите **Обновления → Выбрать локальный ZIP…**. В обоих случаях лаунчер проверяет ECDSA P-256, SHA-256 и файловый манифест.

При ограничении GitHub API сохранённый результат используется до пяти минут. Если связь недоступна, приложение может показать сведения за последние сутки с отметкой времени. Ожидание восстановления квоты сохраняется между запусками. Windows CI проверяет подписанную установку и откат с одноразовым ключом. Для локальной проверки официального релиза используйте постоянный опубликованный ключ проекта в составе доверенной сборки.
