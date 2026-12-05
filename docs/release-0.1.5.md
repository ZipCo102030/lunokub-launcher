# Lunokub v0.1.5 · Stability Update

## Русский

Stability Update объединяет результаты трёх технических аудитов: работа с модами стала надёжнее, а лаунчер — устойчивее к ошибкам.

**Моды и зависимости**
- Lunokub определяет уже установленные моды по файлам на диске, включая зависимости внутри вложенных JAR, и не скачивает их повторно.
- Зависимости пропускаются с учётом версии: если установленная версия старее требуемой, нужный файл будет скачан.
- В окне «Проверка модов» можно сразу скачать отсутствующие зависимости.
- Кнопка «Обновить всё» проверяет и обновляет моды пакетно, сохраняя текущие версии для отката.
- Удалённые моды, ресурспаки и шейдеры попадают в корзину Lunokub, откуда их можно восстановить.
- «Убрать дубли» находит несколько копий одного мода и оставляет самую новую.
- Сравнение версий понимает предварительные релизы (alpha, beta, rc) и форматы вида `mc26.3-0.26.4-fabric`.

**Стабильность**
- Непредвиденные ошибки интерфейса больше не закрывают лаунчер молча: для восстановимых ошибок показывается сообщение, сведения пишутся в `logs/launcher-crash.log`, а критические ошибки не скрываются.
- Исправлено преждевременное освобождение токена отмены при закрытии окна.
- Зависший процесс Java корректно завершается по таймауту.
- Каталог модов больше не подвешивает интерфейс при чтении установленных модов.
- Устранена блокировка редактора профиля после неудачного импорта файлов.
- Лаунчер стал лучше читать метаданные модов: «all»-JAR с вложенными библиотеками (например, Kotlin for Forge) теперь распознаются.

Установщик сохраняет прежнее фирменное оформление Lunokub. Обновление устанавливается поверх предыдущей версии: игровые профили, миры, моды, аккаунты, скины и настройки хранятся отдельно и не затрагиваются.

## English

The Stability Update collects the results of three technical audits: mod handling is more reliable and the launcher recovers from errors more gracefully.

**Mods and dependencies**
- Lunokub detects installed mods from files on disk, including dependencies inside nested JARs, and does not download them again.
- Dependencies are skipped with version awareness: an older installed version is replaced with the required file.
- The mod check window can download missing dependencies right away.
- “Update all” checks and updates mods in a batch while keeping the previous versions for rollback.
- Deleted mods, resource packs and shaders go to the Lunokub trash and can be restored.
- “Remove duplicates” finds several copies of the same mod and keeps the newest one.
- Version comparison understands pre-releases (alpha, beta, rc) and formats such as `mc26.3-0.26.4-fabric`.

**Stability**
- Unexpected UI errors no longer close the launcher silently: recoverable errors show a message and are written to `logs/launcher-crash.log`, while critical errors are not hidden.
- Fixed an early cancellation-token disposal when the window closes.
- A hung Java process is now terminated correctly on timeout.
- The mod catalog no longer freezes the interface while reading installed mods.
- Fixed the profile editor getting stuck after a failed file import.
- Better mod metadata reading: “all” JARs with nested libraries (for example Kotlin for Forge) are now recognized.

The installer keeps Lunokub’s branded look. The update installs over the previous version: game profiles, worlds, mods, accounts, skins and settings are stored separately and are left untouched.
