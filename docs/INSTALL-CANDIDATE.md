# Установка кандидата 0.5.1 / Install the 0.5.1 candidate

Кандидат предназначен для Windows 11 x64. Тестируйте в отдельной учётной записи и отдельной папке. Подтвердите SHA-256 установочного EXE и архива по списку артефактов одного прогона. Для обновления из ZIP дополнительно нужен файл `<archive>.release.json` с подписью доверенного ключа. Отчёт отдельно указывает статус подписи кандидата и проверки обновления.

The candidate targets Windows 11 x64. Test in a separate account and destination. Compare the SHA-256 checksums of the setup EXE and ZIP with those from the same verified run. Updating from the ZIP also requires its `<archive>.release.json` file signed by the trusted release key. The report records the candidate's signing status and update verification separately.

## Чистая установка / Clean installation

1. Запустите EXE в тестовой учётной записи, выберите язык и отдельную папку. Установщик показывает недостающие компоненты перед загрузкой. / Run the EXE in the test account, choose the language and a separate destination. Setup shows which components need downloading.
2. Установщик создаёт ярлыки Ultimate AI Player в меню «Пуск» и на рабочем столе текущего пользователя. Откройте плеер и проверьте ссылку на вкладке **Главная**. Встроенная инструкция доступна по **F1**. / Setup creates Ultimate AI Player shortcuts in the Start menu and on the current user's desktop. Open the player and test a link on **Home**. Press **F1** for offline help.
3. Для Brave включите регистрацию Native Host при установке либо запустите штатную регистрацию для папки `app` только из нужной учётной записи. Установите проверенный Chromium-пакет и сверяйте идентификатор расширения. / To use Brave, enable Native Host registration in setup or register the host for the installed `app` folder from the intended account. Load the verified Chromium package and check its extension ID. [Инструкция Brave / Brave guide](BROWSER.md)

## Обновление и откат / Update and rollback

Когда кандидат одобрен, завершите текущий просмотр. Проверьте резервную копию настроек, укажите существующую папку установки и используйте поддерживаемый подписанный путь обновления. Проверьте запуск, ярлык, очередь и Brave до удаления тестовой копии. Для отката используйте команду **Вернуть предыдущую версию** после сохранения сведений об ошибке. Данные настроек и истории хранятся отдельно от файлов программы.

After approval, close active playback. Check your settings backup, select the existing installation folder and use the supported signed update path. Verify startup, shortcut, queue and Brave before discarding the test copy. Use **Restore previous version** for rollback after saving any diagnostics. Settings and history are stored outside the program files. [Сборка и подпись / Build and signing](RELEASING.md)
