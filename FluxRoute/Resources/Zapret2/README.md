# Каталог рецептов Zapret2 — Igareck Golden/Silver

В каталоге используется источник:

- Проект: https://github.com/igareck/anti-dpi-for-russia
- Файл каталога: `android/app/src/main/assets/nfqws2/catalogue.json`
- Версия каталога: `20261023_public_v1`
- Схема: `igareck.tls.catalogue.v1`
- Исходный commit: `414485f85d1127be6e9a62b8070608f0575b9d9e`
- Состав: 484 рецепта, 23 семейства (45 Golden и 439 Silver).

FluxRoute использует каталог как исходный набор кандидатов, но не предполагает, что все строки автоматически совместимы с любой установленной сборкой Zapret2. Каждый кандидат проходит собственный Lua preflight через `--intercept=0` с проверкой функций обработчиков.

Для рецептов, использующих `blob=reasm_data` вместе с `tls_mod`, в комплект включён файл `Igareck_ActualTLS_20261023_public_v1.lua`. Он проверяет структуру реального ClientHello и при непригодном шаблоне использует штатный fake; сам реальный SNI и полезные данные запроса не переписываются этим guard-модулем. Файл загружается только для тех рецептов, которым он требуется.

Рецепты с `NeedsTimestamps=true` запускаются только если Windows сообщает, что TCP timestamps уже разрешены. FluxRoute не меняет системные TCP-настройки автоматически. Если обязательная Lua-функция или штатный TLS-шаблон отсутствует в установленной сборке Zapret2, preflight отклоняет только этот рецепт и записывает причину.

Подбор выполняется последовательно. Для каждой пробы выделяются временные TCP source ports, а WinDivert raw filter ограничивает обработку этими портами. Обнаружение уже работающих DPI-процессов приводит к остановке подбора, чтобы не смешивать стратегии и не вмешиваться в обычный трафик.

Каталог и guard-модуль взяты из GPL-3.0 проекта Igareck; исходная атрибуция сохранена. FluxRoute также распространяется на условиях GPL-3.0.

## Отдельная установка Windows-runtime Zapret2

Бинарный Windows-runtime не хранится в репозитории и не копируется в папку приложения. При нажатии «Установить / проверить официальный Zapret2» FluxRoute загружает закреплённый upstream-комплект:

- Репозиторий: <https://github.com/bol-van/zapret-win-bundle>
- Коммит: `6eb463a6758fb48cd101bc55dfd057e6e9d98af1`
- Архив: <https://codeload.github.com/bol-van/zapret-win-bundle/zip/6eb463a6758fb48cd101bc55dfd057e6e9d98af1>
- Размер: `19 522 338` байт.
- SHA-256: `5f828239310fed0da587bc09eaa22742615b2a85cf41f55ff28128e22231c6de`
- Каталог установки: `%LOCALAPPDATA%\FluxRoute\engine2`.

Архив проверяется по точному размеру и SHA-256 до распаковки. Из ZIP извлекается только `zapret-winws/`; проверяются `winws2.exe`, штатные Lua-файлы, WinDivert DLL/driver и `cygwin1.dll`. При замене существующего каталога он перемещается в резервную папку, а не удаляется. Legacy `engine/` Flowseal/Zapret1 не используется и не модифицируется.

## Результаты автономного подбора

Запуски и результаты сохраняются в:

- `%LOCALAPPDATA%\FluxRoute\adaptive-logs\<run-id>\` — `run.log` и `events.jsonl`.
- `%LOCALAPPDATA%\FluxRoute\adaptive-results\<run-id>\` — probe/preflight/engine-логи, `best-recipe.json`, `best-profile.args.txt`, `RESULT.txt`.
- `%LOCALAPPDATA%\FluxRoute\adaptive-results\latest-run.json` — последний результат для восстановления UI.

На первом этапе измеритель проверяет IPv4/TCP/HTTPS и ограниченный диапазон настоящего YouTube-видеопотока Googlevideo. Он не оценивает QUIC/HTTP3 и не заменяет длительное воспроизведение в браузере. До подтверждения на Windows и реальной сети найденный профиль следует считать экспериментальным результатом, а не универсально лучшей конфигурацией.
