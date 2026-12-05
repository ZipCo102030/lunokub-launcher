# Архитектура Lunokub

Документ описывает актуальную структуру репозитория после структурного рефакторинга (`refactor/project-structure`).
Это **перестановка файлов без изменения логики**: пространство имён остаётся `Lunokub`, версия `0.1.5`,
дизайн, формат и пути пользовательских данных не меняются, MVVM не вводится, дополнительные проекты не создаются.

Версия приложения `0.1.5` задаётся в `Lunokub.csproj`. Опубликованный релиз `v0.1.5` и установщик не изменяются.

## 1. Общая структура

```text
Lunokub/
├── App.xaml / App.xaml.cs          # точка входа WPF-приложения, глобальные ресурсы и обработчики ошибок
├── Lunokub.csproj                  # единый WPF-проект (net10.0-windows, Version=0.1.5)
├── .gitignore
├── README.md / README.en.md        # документация (RU/EN)
├── CONTRIBUTING.md
│
├── Assets/                         # графические ресурсы: wallpaper-*.jpg, panorama.png, moon-island.png, strings.psv
├── Resources/                      # WPF-словари ресурсов: SourceIcons.xaml, CatalogListStyles.xaml
│
├── Views/                          # пользовательский интерфейс (XAML + .xaml.cs рядом, partial-классы не разделяются)
│   ├── Windows/                    # главные окна приложения
│   ├── Dialogs/                    # модальные диалоги и небольшие окна-уведомления
│   ├── Pages/                      # встраиваемые страницы/виды (UserControl как полноценные виды)
│   └── Controls/                   # переиспользуемые элементы управления
│
├── Models/                         # DTO/модели данных (GameProfile, ProfilePreferences, PackInstallProgress)
│
├── Services/                       # бизнес- и инфраструктурные сервисы
│   ├── Minecraft/                  # запуск игры и игровые ресурсы (LocalGameRunner, InGameAppearance)
│   ├── Java/                       # поиск/загрузка Java (JavaRuntime, JavaProvisioner)
│   ├── Networking/                 # сетевые хелперы и ошибки загрузок (DownloadFailures)
│   ├── Downloads/                  # загрузка и распаковка архивов (PackArchive)
│   ├── Updates/                    # обновление лаунчера (LauncherRelease)
│   ├── Profiles/                   # файлы профилей и ярлыки (ProfileFiles, ProfileShortcut)
│   ├── Catalogs/                   # каталоги контента/модов (GameCatalog, ContentCatalog, ExtendedCatalog, ModrinthMods, CatalogArtwork)
│   └── Appearance/                 # оформление лаунчера, обои, персонажи (LauncherAppearance, LauncherWallpaper, CharacterStore, AvatarModel)
│
├── Mods/                           # управление модами: проверка совместимости, зависимости, дубликаты, обслуживание (ModInspection, ModMaintenance, InstalledMods)
├── Modpacks/                       # сборки: очередь установки, каталоги-паки, FTB/CurseForge-импорт (PackInstallQueue, CatalogPackInstall, FtbPackDownload, FtbLocalImport, LegacyPackDownload)
├── Installers/                     # установка Minecraft и загрузчиков модов (VanillaInstaller, ModLoaderInstaller, LoaderDownloads)
├── Backups/                        # резервное копирование и восстановление профилей и миров (ProfileBackup, WorldBackups)
│
├── Localization/                   # компоненты локализации (LauncherLanguage; разметка {loc:Loc}, словарь Assets/strings.psv)
├── Configuration/                  # настройки приложения (LauncherSettings, CatalogCredential)
├── Diagnostics/                    # журналы и обработка ошибок (CrashLog)
│
├── installer/                      # фирменный установщик Lunokub (Inno Setup 6 + скрипты)
├── docs/                           # документация (ARCHITECTURE.md, release-0.1.5.md, ...)
└── .github/                        # инфраструктура GitHub (workflows/publish-installer.yml)
```

Созданы папки (без пустых/избыточных): `Views/Windows`, `Views/Dialogs`, `Views/Pages`, `Views/Controls`,
`Models`, `Services/Minecraft`, `Services/Java`, `Services/Networking`, `Services/Downloads`, `Services/Updates`,
`Services/Profiles`, `Services/Catalogs`, `Services/Appearance`, `Mods`, `Modpacks`, `Installers`, `Backups`,
`Localization`, `Configuration`, `Diagnostics`, `Resources`. `Utilities`/`Unused` не создаются — подходящих файлов нет;
вспомогательная логика остаётся внутри соответствующих сервисов/моделей. `Assets`, `installer`, `docs`, `.github`
существовали ранее.

## 2. Назначение основных директорий

| Директория | Назначение |
|---|---|
| `Views/Windows` | Окна: `MainWindow` (+partial `MainWindow.Wallpaper`, `ProfileEditorWindow`+`ProfileEditorWindow.Maintenance`), `ModCatalogWindow`, `CreateProfileWindow`, `SettingsWindow`, `ProfileEditorWindow`, `PackUpdateWindow`, `ContentLoaderWindow`, `AppearanceSetupWindow`, `JournalWindow`. |
| `Views/Dialogs` | `LauncherDialog`, `CurseManualDownloadWindow`, `CurseManualBatchWindow`, `SaveNotice`. |
| `Views/Pages` | `LibraryView`, `SettingsView`. |
| `Views/Controls` | `CharacterView`, `StartupSplash`. |
| `Models` | Простые модели данных без представления. |
| `Services/*` | Логика приложения, не зависящая от конкретного окна; см. таблицу выше. |
| `Mods` | Сканирование установленных модов, проверка зависимостей/совместимости/встроенных JAR, устранение дубликатов и обслуживание (ранее внесённые исправления аудитов сохранены). |
| `Modpacks` | Установка/импорт/обновление сборок, очередь загрузок, ручная загрузка CurseForge. |
| `Installers` | Установка vanilla-Minecraft и модлоадеров (Fabric/Forge/NeoForge/Quilt). |
| `Backups` | Бэкап/восстановление профилей и миров. |
| `Localization` | `LauncherLanguage`, текущий язык, fallback `en`; строки в `Assets/strings.psv`. |
| `Configuration` | `LauncherSettings`, `CatalogCredential`; хранилище настроек не меняется. |
| `Diagnostics` | `CrashLog`; глобальные обработчики исключений в `App`. |
| `Resources` | WPF-словари `SourceIcons.xaml`, `CatalogListStyles.xaml`. |
| `Assets` | Растр/вектор/шрифтовые ресурсы, `strings.psv`. |
| `installer` | `Lunokub.iss`, `Build-Installer.ps1`, `Lunokub.ico`, `Lunokub-Wizard.png`, `Setup-Lunokub.cmd`. |
| `docs` | Архитектура, заметки о релизах. |
| `.github` | `workflows/publish-installer.yml`. |

## 3. Ключевые компоненты приложения

- **App** (`App.xaml`, `App.xaml.cs`): глобальные ресурсы, `{loc:Loc}`-расширение, объединение словарей
  `Resources/SourceIcons.xaml` и `Resources/CatalogListStyles.xaml`, глобальная обработка ошибок, запуск `MainWindow`.
- **MainWindow** (+ `MainWindow.Wallpaper`, `MainWindow` partials): главное окно, `settingsStore`, `CancellationTokenSource windowLifetime`,
  `OnClosed` отменяет токен (не `Dispose`), навигация к страницам/диалогам, обои.
- **ProfileEditorWindow** (+ `ProfileEditorWindow.Maintenance`): редактор сборки/профиля, моды, бэкапы.
- **ModCatalogWindow**: каталог модов, асинхронная перезагрузка, установка, проверка зависимостей, «Скачать зависимости», «Убрать дубли».
- **CreateProfileWindow / LauncherDialog / SaveNotice / CurseManual***: создание профиля, диалоги, ручная загрузка CurseForge.
- **CharacterView / StartupSplash**: персонаж (скины/плащи) и стартовый сплэш.
- **LauncherSettings / SettingsStore** (`Configuration`): `%LOCALAPPDATA%\Lunokub\settings.json`; профили `%LOCALAPPDATA%\Lunokub\profiles`; формат не меняется.
- **LauncherLanguage** (`Localization`): `Assets/strings.psv`, ресурс `Lunokub.Assets.strings.psv`, `LauncherLanguage.Text/Current`.
- **LocalGameRunner** (`Services/Minecraft`): запуск Minecraft (не вызывается в этом раунде).
- **Catalogs** (`Services/Catalogs`): Modrinth/CurseForge/ATLauncher/FTB, `CompareVersions`, кэш.
- **Installers / Modpacks / Mods**: установка и обслуживание контента.
- **LauncherRelease** (`Services/Updates`): `Installed`, `CheckAsync`, лента `api.github.com/.../releases/latest`; `LauncherRelease.Installed=0.1.5.0`.
- **CrashLog** (`Diagnostics`): журнал ошибок.

Пространство имён `Lunokub` для всех типов сохранено; `x:Class` в XAML не менялся; перемещения сделаны через `git mv`.

## 4. Связи основных подсистем

```text
App → MainWindow → (Views/Dialogs, Views/Pages, Views/Controls)
Views → Services / Models / Mods / Modpacks / Installers / Backups / Localization / Configuration / Diagnostics
Views/Windows|Dialogs|Pages → Views/Controls (вложенные элементы)
Services/Catalogs → Services/Networking + Services/Downloads
Mods / Modpacks → Services/Catalogs + Services/Downloads + Services/Networking + Installers
Modpacks → Mods + Backups + Services/Profiles
Installers → Services/Java + Services/Networking + Services/Downloads
Services/Minecraft → Services/Java + Services/Profiles + Installers + Mods
Services/Profiles → Configuration + Models
Services/Appearance → Assets + Configuration
Services/Updates → Services/Networking
Diagnostics → (используется App и Views)
```

Циклов в коде не добавлено; общие модели вынесены в `Models`. Структура совпадает с плоским пространством имён `Lunokub`.

## 5. Точки входа

- **Приложение:** `App.xaml` / `App.xaml.cs`; `StartupUri="Views/Windows/MainWindow.xaml"`-эквивалент через запуск `MainWindow`; рабочий каталог не важен благодаря pack-URI (`/Assets/...`, `/Resources/...`).
- **Окна:** см. `Views/Windows`, `Views/Dialogs`.
- **Запуск игры:** `Services/Minecraft/LocalGameRunner`.
- **Обновление лаунчера:** `Services/Updates/LauncherRelease.CheckAsync`.
- **Установщик Lunokub:** `installer/Lunokub.iss` → собирается `installer/Build-Installer.ps1`.
- **Портативная установка:** `installer/Setup-Lunokub.cmd` (+ `Lunokub-App.zip`, рядом со скриптом или на уровень выше).
- **CI:** `.github/workflows/publish-installer.yml`.

## 6. Сборка

Единый проект, SDK-style. `Lunokub.csproj`: `net10.0-windows`, WPF, `Version=0.1.5`, `ApplicationIcon=installer\Lunokub.ico`,
ресурсы `Assets\**\*` и `Resources\**\*` (`Page`/`Resource`), локализация `Assets\strings.psv` (EmbeddedResource `Lunokub.Assets.strings.psv`).
Явные `<Compile>` не нужны; `bin/`, `obj/` игнорируются.

```powershell
# чистая Debug
dotnet build Lunokub.csproj -c Debug --nologo -t:Rebuild
# чистая Release
dotnet build Lunokub.csproj -c Release --nologo -t:Rebuild
```

Требование: **0 предупреждений, 0 ошибок**. Результат: `bin\Debug\net10.0-windows\Lunokub.exe` / `bin\Release\net10.0-windows\Lunokub.exe`.

### WPF-ресурсы и пути после переноса

- `x:Class`, `xmlns`, `xmlns:x`, `xmlns:loc` не меняются; XAML и `.xaml.cs` лежат в одной папке.
- `ResourceDictionary Source`, `MergedDictionaries` используют **абсолютные pack-URI от корня**: `/Resources/SourceIcons.xaml`, `/Resources/CatalogListStyles.xaml`.
- Изображения/иконки — абсолютные pack-URI `/Assets/...` (например `/Assets/moon-island.png`, `/Assets/panorama.png`, `wallpaper-*.jpg`).
- Код, загружающий ресурсы, использует `pack://application:,,,/Assets/...` / `Lunokub.Assets...`, не относительные пути от текущего окна.
- Build Action проверяется: XAML `Page`, словари `Resource`, ассеты `Resource`, `strings.psv` `EmbeddedResource`, `Setup-Lunokub.cmd`/скрипты `None`/copy-content по необходимости.
- Пользовательские данные (`settings.json`, `profiles`, `saves`, `mods`, аккаунты/токены/скины/плащи) **не в репозитории** и не перемещаются.

## 7. Механизм создания установщика

Фирменный установщик Inno Setup 6 сохранён без изменения дизайна. Файлы в `installer/`:

- `Lunokub.iss` — скрипт Inno Setup (тёмный мастер, RU/EN, `SetupIconFile`, `WizardImageFile`, `OutputBaseFilename=Lunokub-Setup-<ver>-Windows-x64`, `WizardStyle=modern dark polar`, `WizardSizePercent=116`, `UninstallDisplayIcon`), пути `$PSScriptRoot`-относительные и `..\Assets\moon-island.png` сохранены.
- `Build-Installer.ps1` — `dotnet publish -c Release -r win-x64 --self-contained true`, проверка payload (нет локальных данных/секретов), вызов `ISCC.exe`, `OutputBaseFilename`, SHA256 `.sha256`. Пути относительны `$PSScriptRoot`; выход в `bin\Release\installer`. Не публикует.
- `Lunokub.ico`, `Lunokub-Wizard.png`, `..\Assets\moon-island.png` — брендинг.
- `Setup-Lunokub.cmd` — портативная установка из `Lunokub-App.zip`; `%~dp0` → каталог скрипта `installer\`, поэтому архив ищется рядом со скриптом `%~dp0Lunokub-App.zip`, с fallback `%~dp0..\Lunokub-App.zip`. Никто в репозитории на него не ссылается; `%~dp0` сохранён.

```powershell
# тестовая сборка установщика (не публикует, не трогает v0.1.5 на GitHub)
powershell -File installer\Build-Installer.ps1 -CompilerPath <путь к ISCC.exe>
# Inno Setup 6.7.4: ...\bin\Release\installer-tools\InnoSetup6\ISCC.exe
```

Опубликованный `Lunokub-Setup-0.1.5-Windows-x64.exe` + `.sha256` (GitHub Release `v0.1.5`) не изменяется.

### GitHub Actions

`.github/workflows/publish-installer.yml`: на `release.published` / `workflow_dispatch`, скачивает установщик + `.sha256` из Release,
проверяет SHA256, упаковывает NuGet `Lunokub.Windows.Installer`, публикует в GitHub Packages. Пути относительно корня репо;
перенос `Setup-Lunokub.cmd`/`installer/*` сборки не ломает. Workflow не изменён. (Опубликованный v0.1.5-артефакт не затрагивается.)

## 8. Правила размещения новых файлов

1. **UI:** окно → `Views/Windows`; диалог → `Views/Dialogs`; полноценная страница → `Views/Pages`; переиспользуемый контрол → `Views/Controls`. XAML + `.xaml.cs` рядом; partial-классы в одной папке; namespace `Lunokub`.
2. **Модель данных** без поведения → `Models`.
3. **Сервис:** классифицируй по ответственности, а не по имени. Minecraft→`Services/Minecraft`, Java→`Services/Java`, HTTP→`Services/Networking`, загрузка/архивы→`Services/Downloads`, обновления→`Services/Updates`, профили→`Services/Profiles`, каталоги→`Services/Catalogs`, оформление→`Services/Appearance`. Иначе — подходящий `Mods`/`Modpacks`/`Installers`/`Backups`. Не создавай `Utilities`, если нет реального содержимого.
4. **Моды** → `Mods`; **сборки** → `Modpacks`; **установка MC/загрузчиков** → `Installers`; **бэкапы** → `Backups`.
5. **Локализация** → `Localization` + строки в `Assets/strings.psv`; **настройки** → `Configuration`; **логи/ошибки** → `Diagnostics`.
6. **WPF-ресурсы** → `Resources`, графика → `Assets`; ссылки — абсолютные pack-URI; проверять Build Action.
7. **Установщик** → `installer`; **документация** → `docs`; **CI** → `.github/workflows`.
8. **Корень** хранит только `App.*`, `Lunokub.csproj`, `.gitignore`, `README*`, `CONTRIBUTING.md`. Не добавлять исходники в корень.
9. **Не менять** версию `0.1.5`, пространство имён, пользовательские пути/форматы, не вводить MVVM/доп. проекты, не переписывать работающие компоненты ради структуры. Не коммитить `bin/`, `obj/`, секреты, пользовательские данные. Перемещения — `git mv`.

## 9. Пользовательские данные (не затрагиваются)

`%LOCALAPPDATA%\Lunokub\settings.json`, `%LOCALAPPDATA%\Lunokub\profiles`, `release-feed.txt`, игровые `saves/mods/resourcepacks/shaderpacks`, аккаунты/токены/скины/плащи — вне репозитория; формат и пути не меняются. Версия приложения `0.1.5`.
