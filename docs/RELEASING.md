# Подписанные выпуски и проверка обновления

Лаунчер проверяет публичные выпуски GitHub по HTTPS через API и резервные адреса GitHub Releases. Стабильный канал принимает опубликованные выпуски с тегом `vX.Y.Z`. Тестовый канал принимает опубликованные предварительные выпуски `vX.Y.Z-test.N`. [Официальный репозиторий](https://github.com/kirill-semin-ai/ultimate-ai-player)

## Последнее ручное обновление с 0.3.0

1. Закройте лаунчер и плеер. Получите проверенный `Ultimate-AI-Player-0.4.0-win-x64.zip` из согласованного канала и сверьте его SHA-256 с контрольной суммой, полученной через доверенный источник. Совпадение хэша подтверждает целостность переданного файла. Подлинность подписанного выпуска проверяется отдельно.
2. В PowerShell 7.4 или новее выполните команды ниже. Укажите фактический путь скачанного ZIP. Снимайте метку скачивания только с уже проверенного архива.

   ```powershell
   $zip = (Resolve-Path -LiteralPath '.\Ultimate-AI-Player-0.4.0-win-x64.zip').Path
   Get-FileHash -LiteralPath $zip -Algorithm SHA256
   ```

   После сверки SHA-256 распакуйте архив в новую папку и проверьте план установки.

   ```powershell
   Unblock-File -LiteralPath $zip
   $folder = Join-Path ([IO.Path]::GetTempPath()) ('ultimate-ai-player-0.4.0-' + [Guid]::NewGuid().ToString('N'))
   Expand-Archive -LiteralPath $zip -DestinationPath $folder
   $installer = Join-Path $folder 'Ultimate-AI-Player-0.4.0/Install-Launcher.ps1'
   & $installer
   ```

3. Если путь в плане соответствует существующей установке, выполните `& $installer -Apply`. Для нестандартной папки передайте один и тот же `-InstallRoot 'D:\путь-к-текущей-установке'` в обе команды. По умолчанию установка находится в `%LOCALAPPDATA%\Programs\UltimateAIPlayer`. Запустите лаунчер с существующего ярлыка, проверьте версию, настройки и очередь. В штатной установке регистрация браузерного хоста выключена.

При необходимости закройте лаунчер и запустите `Rollback-Launcher.ps1` из того же распакованного пакета. Сначала проверьте план, затем передайте `-Apply` и при необходимости тот же `-InstallRoot`. Установка и откат возвращают файлы программы из транзакции. Настройки, история и очереди хранятся отдельно от этих файлов.

## Постоянный ключ владельца

Для 0.4.0 используйте тот же постоянный ключ, которым подписан выпуск 0.3.2. Инструкция генерации ниже предназначена для первичной настройки.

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
4. После проверки [аудита публикации](../PUBLIC_RELEASE_AUDIT.md) дождитесь успешного прогона **Windows x64 launcher** для текущего коммита `main`. В **Actions → Prepare signed GitHub release → Run workflow** выберите `main`, укажите `version` равным `0.4.0` и введите `PREPARE DRAFT` в поле `confirm`. Если настроено обязательное одобрение, проверяющий одобряет задание среды `public-release`. Откройте черновик `v0.4.0` и проверьте его коммит, ZIP, `SHA256SUMS.txt` и `Ultimate-AI-Player-0.4.0-win-x64.zip.release.json`. Публикацию выполняет владелец отдельным действием. При наличии настройки включите неизменяемые релизы до первой публикации.

Файл `<archive>.release.json` содержит подпись ECDSA P-256 с SHA-256 для идентификатора репозитория, версии, архитектуры, имени архива, его SHA-256 и commit. При установке лаунчер также сверяет файловый манифест. `SHA256SUMS.txt` удобен для сверки скачивания, а происхождение пакета подтверждает подпись с закреплённым открытым ключом.

Сборка без закреплённого ключа сохраняет ручную установку и показывает, что установка из интерфейса недоступна. Для проверки автообновления используйте установленную сборку с постоянным открытым ключом. При ротации ключа распространяйте новую доверенную сборку для ручной установки и публикуйте следующие пакеты с её ключом.

## Черновик с локальной подписью

Этот вариант сохраняет закрытый ключ исключительно на компьютере владельца. Из успешного Windows CI на текущем коммите `main` возьмите ZIP, `SHA256SUMS.txt` и остальные файлы артефакта. Сравните SHA-256 ZIP с журналом и каталогом контрольных сумм. Отпечаток закреплённого ключа в том же журнале должен совпасть с отпечатком вашего открытого SPKI. В примере `$publicFile` и `$privateFile` уже указывают на существующие файлы, а `$assets` — на папку с артефактом.

```powershell
$archive = Join-Path $assets 'Ultimate-AI-Player-0.4.0-win-x64.zip'
$revision = (git rev-parse HEAD).Trim()
$env:UAI_RELEASE_PUBLIC_KEY = [IO.File]::ReadAllText($publicFile).Trim()
try {
    $env:UAI_RELEASE_SIGNING_KEY = [IO.File]::ReadAllText($privateFile)
    .\launcher\Installer\Sign-Release.ps1 -Archive $archive -Version '0.4.0' -Revision $revision
} finally {
    Remove-Item Env:UAI_RELEASE_SIGNING_KEY -ErrorAction SilentlyContinue
}
$proof = Get-Item -LiteralPath "${archive}.release.json"
"$((Get-FileHash -LiteralPath $proof.FullName).Hash.ToLowerInvariant())  $($proof.Name)" |
    Add-Content -LiteralPath (Join-Path $assets 'SHA256SUMS.txt')
```

Запускайте команды из проверенной копии того же коммита. В GitHub выберите **Releases → Draft a new release**. Укажите новый тег `v0.4.0` и проверенный коммит как цель, загрузите файлы артефакта вместе с подписью и сохраните черновик через **Save draft**.

## Графический установщик

`Build-GuiSetup.ps1 -Version 0.4.0` добавляет в каталог релиза отдельный `Ultimate-AI-Player-0.4.0-setup-win-x64.zip` и его SHA-256. Встроенное обновление из 0.3.2 продолжает использовать `Ultimate-AI-Player-0.4.0-win-x64.zip` и его подписанный `.release.json`. ECDSA проверяет пакет обновления. Проверка издателя Windows для Setup.exe зависит от отдельной Authenticode-подписи. [Установка для пользователя](SETUP.md)

## Проверка обновления и отката

- Из `0.3.2` или `0.3.2-test.1` выберите стабильный канал и откройте **Обновления → Проверить обновления**. При HTTP 403 с исчерпанной квотой или HTTP 429 лаунчер использует официальный `/releases/latest`. Он проверяет перенаправление в этом репозитории, затем наличие ZIP и файла подписи. Для поиска тестовых выпусков используется отдельная лента `/releases.atom` с недавними тегами `-test.N`.
- Если выпуск остаётся черновиком или исчерпан лимит API в `0.3.1`, положите официальный ZIP и подписанный `<имя ZIP>.release.json` в одну папку. В лаунчере выберите **Обновления → Выбрать локальный ZIP…**. Локальный путь использует те же проверки ECDSA P-256, SHA-256 и файлового манифеста.
- Завершите воспроизведение, подтвердите **Установить и перезапустить…** и проверьте запуск `0.4.0`, текущие настройки, ярлык, историю, очередь и прогресс. Затем выберите **Вернуть предыдущую версию** и проверьте восстановление исходной версии и пользовательских данных.
- Сохранённый результат проверки используется до пяти минут. При недоступности сети можно увидеть сведения за последние сутки с указанием времени проверки. Время восстановления квоты сохраняется между запусками.
- Windows CI проверяет обновление с трёх исходных версий с одноразовым ключом, включая скачивание с имитацией HTTP 403 и 429 для `0.3.2` и `0.3.2-test.1`. Для локальной приёмки официального релиза используйте постоянный ключ проекта.
