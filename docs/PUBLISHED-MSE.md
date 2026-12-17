# Открытые фрагменты MediaSource / Published MediaSource fragments

Автор страницы может объявить манифест разрешённого видео в атрибуте `data-uap-public-source` соответствующего элемента `video`. Ссылка вида `/media/film.uap-mse.json` указывает манифест на том же HTTPS-origin. Пользователь выбирает запущенное видео в Brave, передаёт опубликованный источник и запускает просмотр в Ultimate AI Player.

The page author can declare an authorized video manifest in the `data-uap-public-source` attribute of its `video` element. A URL such as `/media/film.uap-mse.json` must use the same HTTPS origin. The viewer selects the playing video in Brave, hands off its published source, then starts it in Ultimate AI Player.

## Контракт / Contract

- Адрес манифеста заканчивается на `.uap-mse.json`, сервер отвечает `application/vnd.ultimateaiplayer.mse+json`.
- The manifest URL ends in `.uap-mse.json` and responds with `application/vnd.ultimateaiplayer.mse+json`.
- JSON содержит `version: 1` и массив `segments` с полями `url, bytes, sha256`. В первом элементе идут байты инициализации, далее следуют последовательные фрагменты fMP4. Каждый элемент описывает отдельный HTTP-ресурс. Длина измеряется в байтах, SHA-256 записывается 64 шестнадцатеричными символами.
- The JSON contains `version: 1` and a `segments` array with `url, bytes, sha256`. The first entry is the initialization segment, followed by consecutive fMP4 fragments. Each entry refers to a separate HTTP resource. Lengths are measured in bytes and SHA-256 uses 64 hexadecimal characters.
- Поддерживается конечное мультиплексированное AVC/AAC-видео с одной шкалой медиа-времени. Отдавайте манифест и каждый блок анонимно с того же HTTPS-origin по неизменным адресам. Ресурсы с перенаправлениями, данными доступа, шифрованием или непроверяемыми фрагментами отклоняются.
- The supported layout is finite muxed AVC/AAC with one media timeline. Serve the manifest and each immutable segment anonymously on the same HTTPS origin. Redirects, access credentials, encryption and unverifiable fragments are rejected.
- Инициализация содержит `ftyp + moov` с одной дорожкой каждого типа `AVC1 / AAC-LC` и локальными ссылками на данные. Используйте прямую шкалу кадров без списков монтажа `edts`. Каждый следующий ресурс содержит `moof + mdat` и может начинаться с `styp`. Начинайте фрагмент с точки произвольного доступа. Глобальный индекс `mfra` не входит в список фрагментов. Лимиты составляют 2–4096 записей, по 1 МиБ на манифест и инициализацию, 12 МиБ на медиафрагмент и 8 ГиБ на весь поток.
- Initialization contains `ftyp + moov` with one track of each type in `AVC1 / AAC-LC` and self-contained data references. Use a continuous timeline without `edts` edit lists. Each subsequent resource contains `moof + mdat` and may start with `styp`. Start a fragment on a random-access point. Leave the global `mfra` index out of the fragment list. Limits are 2–4096 entries, 1 MiB each for the manifest and initialization, 12 MiB per media fragment, and 8 GiB in total.

Плеер проверяет размер, хеш и контейнер каждого запрошенного блока до передачи его в mpv. Предварительная проверка только первых блоков сокращает ожидание старта. Пауза, завершение и перемотка работают в отдельном окне mpv и зависят от индекса и размещения ключевых кадров в исходном fMP4. Для другого качества или озвучки опубликуйте отдельный согласованный поток или используйте поддерживаемые HLS/DASH. Передача состояния исходной вкладки и переключение раздельных SourceBuffer внутри сессии не входят в этот контракт.

The player checks each requested block's length, hash and container before exposing it to mpv. It checks the initial blocks first so it can start without waiting for the entire video. Pause, stop and seek run in mpv, and seek accuracy depends on the source's indexing and keyframes. Publish a separate stream for a different quality or dub, or use a supported HLS/DASH manifest. The contract does not transfer the tab's playback state or switch separate SourceBuffers within a session.

Если страница оставляет поток только в памяти браузера, продолжите просмотр в ней. / If the source is available only inside the browser, continue playback on the original page. [Инструкция Brave / Brave guide](BROWSER.md)
