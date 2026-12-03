<div align="center">
  <img src="Assets/moon-island.png" width="104" alt="Логотип Lunokub">
  <h1>Lunokub</h1>
  <p>Лаунчер Minecraft Java Edition для Windows</p>
  <p>
    <a href="https://github.com/Zxc88882763551/lunokub-launcher/releases"><strong>Скачать для Windows</strong></a> ·
    <a href="https://github.com/Zxc88882763551/lunokub-launcher/issues/new/choose">Сообщить об ошибке</a> ·
    <a href="https://www.donationalerts.com/r/zipco_1">🌙 Поддержать проект</a>
  </p>
</div>

Хочешь поиграть в чистый Minecraft, поставить пару модов или попробовать готовую сборку? В Lunokub всё это можно сделать из одной библиотеки. У каждого экземпляра своя папка с мирами, модами и настройками.

![Библиотека Lunokub при первом открытии](docs/screenshots/library.png)

## Что уже работает

- **Версии и сборки.** Устанавливай Vanilla, выбирай загрузчик модов, импортируй архивы и группируй экземпляры. Установка и запуск доступны отдельными кнопками.
- **Каталоги.** Ищи моды, ресурспаки и шейдеры в Modrinth. Lunokub подбирает файлы по версии Minecraft и загрузчику.
- **Очередь загрузок.** Ставь установку на паузу и возвращайся к ней после закрытия лаунчера. Проверенные файлы сохраняются в кэше.
- **Оформление.** Шесть тем, свои обои и лёгкая анимация падающей звезды в «Лунной ночи».

<details>
<summary>Посмотреть окно оформления</summary>

![Параметры оформления чистого Lunokub](docs/screenshots/appearance.png)

</details>

## Как установить

1. Скачай `Lunokub-Windows-x64.zip` на странице [Releases](../../releases).
2. Распакуй архив в отдельную папку и открой `Lunokub.exe`.
3. Нажми **«Добавить экземпляр»**, выбери версию Minecraft и установи её. Когда файлы будут готовы, появится кнопка **«Запустить»**.

Сборка рассчитана на Windows x64 и включает среду .NET. Java для Minecraft настраивается внутри лаунчера.

## Статус проекта

Lunokub в активной разработке. В тестовой версии доступен локальный профиль. Вход Microsoft пока не подключён. Для каталога CurseForge разработчику нужен свой ключ в переменной среды `LUNOKUB_CURSEFORGE_API_KEY`; тестовый архив выпускается без ключа.

Если что-то не получилось, укажи в [Issues](../../issues) версию Lunokub, версию Minecraft и шаги, на которых возникла ошибка.

## Сообщество и поддержка

- [Сообщить об ошибке или предложить функцию](https://github.com/Zxc88882763551/lunokub-launcher/issues/new/choose).
- [Порядок работы с проектом](CONTRIBUTING.md) для тех, кто хочет помочь с кодом или тестированием.
- [Поддержать разработку через DonationAlerts](https://www.donationalerts.com/r/zipco_1). Донаты помогают тестировать сборки, исправлять ошибки и выпускать обновления.

## Разработчики

- **[ZipCo](https://github.com/Zxc88882763551)** — создатель и разработчик Lunokub.

## Сборка из исходников

Понадобятся Windows x64 и .NET 10 SDK.

```powershell
dotnet build Lunokub.csproj -c Release
dotnet publish Lunokub.csproj -c Release -r win-x64 --self-contained true
```

Чтобы собрать установщик, установи Inno Setup и выполни в папке проекта:

```powershell
.\installer\Build-Installer.ps1
```

Файл `Lunokub-Setup-<версия>-Windows-x64.exe` появится в папке `bin/Release/installer`. Установщик работает для текущего пользователя и хранит файлы приложения отдельно от игровых профилей.

Lunokub — независимый проект, не связанный с Mojang или Microsoft.
