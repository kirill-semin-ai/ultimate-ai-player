# Сторонние компоненты / Third-party notices

## Что распространяется в архиве

- .NET и Windows Desktop Runtime (.NET/WPF) входят в автономную Windows x64-сборку. Основная лицензия MIT. Тексты лицензий и применимые сторонние уведомления из точных runtime-пакетов NuGet находятся в папке `licenses/` внутри ZIP. [dotnet/runtime](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) · [dotnet/wpf](https://github.com/dotnet/wpf/blob/main/LICENSE.TXT)
- Оригинальный код Windows-лаунчера, обновлятора, браузерного хоста, расширений и скриптов, права на который принадлежат владельцу проекта, распространяется по утверждённой владельцем лицензии MIT. Исходники, установочный ZIP и ZIP расширений содержат текст лицензии. Условия и уведомления сторонних компонентов сохраняются отдельно. [MIT License](LICENSE)

## Что устанавливается отдельно

| Компонент | Источник и условия |
| --- | --- |
| mpv, mpv-AnimeJaNai 3.13.0, AnimeJaNai/Upscale и CUDA/TensorRT | Установленная копия пользователя. Состав и лицензии зависят от официальной сборки. [Источники и версии](SOURCES.md) |
| FFmpeg | Используется доступная копия пользователя. Конкретные условия LGPL/GPL зависят от настройки и включённых компонентов. [FFmpeg legal](https://ffmpeg.org/legal.html) |
| yt-dlp | Лаунчер получает официальный Windows-бинарник отдельно при запросе пользователя. У исходников и отдельных зависимостей, включённых в готовый бинарник, свои условия. [Лицензии yt-dlp](https://github.com/yt-dlp/yt-dlp#license) |
| PowerShell 7.4+, Deno или Node.js | Устанавливаются пользователем из официальных источников. [PowerShell](https://github.com/PowerShell/PowerShell/blob/master/LICENSE.txt) · [Deno](https://github.com/denoland/deno/blob/main/LICENSE.md) · [Node.js](https://github.com/nodejs/node/blob/main/LICENSE) |
| LiveActionV1 SPAN | CC BY-NC-SA 4.0 по заявлению автора. Используется существующая модель пользователя. [Карточка модели](https://openmodeldb.info/models/2x-LiveActionV1-SPAN) |
| RIFE 4.26 Heavy и модели AnimeJaNai | Используются существующие веса. Самостоятельное право на распространение конкретных файлов весов в этом проекте не установлено. [Каталог точных файлов и происхождение](models/catalog.json) |

В релизном ZIP нет моделей, CUDA/TensorRT, сторонних плееров, медиафайлов и кешей движков. Для добавления таких материалов сначала подтвердите права на конкретный файл и включите требуемые уведомления.
