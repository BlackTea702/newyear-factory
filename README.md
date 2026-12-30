# ❄ Новогодний завод

Новогодняя индустриальная сборка для **Minecraft 1.21.1 / NeoForge 21.1.269**:
Create 6.0.10, Create: Aeronautics 1.2.1, поезда, аэростаты, заводы, зимний декор
и **169 модов**. Лаунчер умеет запускать игру и играть с друзьями через tunn3l.sh.

![Экран загрузки](pack-src/loading/factory_night.png)

## Скачать

- **Установщик (рекомендуется):** [NewYearSetup.exe](https://github.com/BlackTea702/newyear-factory/releases/latest/download/NewYearSetup.exe) — около 54 МБ.
- **Только лаунчер:** [NewYearLauncher.exe](https://github.com/BlackTea702/newyear-factory/releases/latest/download/NewYearLauncher.exe) — около 59 МБ.
- **Все релизы:** [github.com/BlackTea702/newyear-factory/releases](https://github.com/BlackTea702/newyear-factory/releases)

Прямые ссылки на файлы выше ведут на последний опубликованный Release.

## Как ставится игра

1. Скачай **NewYearSetup.exe** и выбери папку установки.
2. Установщик кладёт туда лаунчер и создаёт ярлык. Сам установщик маленький:
   **игровые файлы в него не входят**.
3. При первом запуске лаунчер сам скачивает с GitHub Releases в выбранную папку:
   - `runtime-jre.zip` — Java 21;
   - `runtime-minecraft.zip` — Minecraft, NeoForge и библиотеки;
   - `game.zip` — моды, конфиги, ресурспаки и готовый мир.

Загрузка идёт по HTTPS с GitHub, с прогрессом, проверкой SHA-256 и докачкой
прерванных файлов. Нужен интернет и около **3 ГБ** свободного места на время
загрузки; после распаковки папка занимает примерно 1,8 ГБ. Мир, настройки и
скачанные файлы остаются в папке, которую ты выбрал при установке.

Если запустить **NewYearLauncher.exe** отдельно, он скачает те же файлы в
папку, где лежит сам лаунчер. Поэтому для отдельного лаунчера лучше создать
пустую папку, например `D:\Games\NewYear`.

## Что внутри сборки

- Minecraft 1.21.1, NeoForge 21.1.269, Java 21 Temurin, ZGC.
- Create 6.0.10 + Create: Aeronautics 1.2.1, Create: Steam 'n' Rails, Create: Stuff Additions и другие аддоны.
- Карта: Xaero's Minimap + Xaero's World Map; зум: Just Zoom (по умолчанию **Z**, настройки — **B**).
- Свой экран загрузки и рождественский интерфейс; локальный ресурспак **No Snowy Grass**.
- Готовый мир **New Year 2027** и офлайн-ник для игры с друзьями.
- Квестовой линии нет. Мод Christmas Hearthlight, менявший текстуры травы и включавший снег вместо дождя в тёплых биомах, удалён.

Полный список модов — в [MODS.md](MODS.md).

## Игра с друзьями

1. Хост нажимает «Создать мир для друзей» и в игре открывает мир для сети.
2. Лаунчер сам поднимет туннель `tunn3l.sh` и покажет код вида `tunn3l.sh:12345`.
3. Другу нужен тот же лаунчер и та же версия сборки; он вставляет код в поле «Подключиться к другу».

## Требования

- Windows 10/11 x64.
- 16 ГБ ОЗУ (в лаунчере можно выбрать 6–12 ГБ для игры; по умолчанию 8 ГБ).
- Интернет для первой загрузки. Для сетевой игры через `tunn3l.sh` нужен доступ к этому сервису.

## Состав репозитория

| Путь | Что там |
|---|---|
| `launcher-cs/` | Исходники лаунчера (C#, WPF, .NET 10): интерфейс, запуск Minecraft, туннель, загрузчик сборки с GitHub |
| `pack-src/` | Исходники локального ресурспака No Snowy Grass, манифест ресурспаков и экран загрузки |
| `MODS.md` | Список 169 модов и ресурспаков |

Сами игровые файлы (`game.zip`, `runtime-jre.zip`, `runtime-minecraft.zip`) и
`manifest.json` лежат в ассетах GitHub Releases. Лаунчер читает:

`https://github.com/BlackTea702/newyear-factory/releases/latest/download/manifest.json`

и скачивает перечисленные в нём файлы.

## Разработка

```powershell
dotnet publish launcher-cs\NewYearLauncher.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -o dist
```

Для теста загрузчика без GitHub можно временно задать переменную
`NEWYEAR_PACK_BASE` — URL каталога, где лежат `manifest.json` и архивы.

## Авторы и лицензии

Сборка неофициальная. Моды, ресурспаки и Minecraft принадлежат их авторам;
файлы сборки публикуются для игры с друзьями. Исходники лаунчера открыты в
этом репозитории для просмотра и сборки.
