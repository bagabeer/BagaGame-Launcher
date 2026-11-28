# Лаунчер — оптимизация и исправления (рабочий список)

Памятка по всем найденным проблемам лаунчера и плагина `Media.catalog.BG`.
Ведём по пунктам — по мере прохода вычёркиваем.

---

## Уже сделано (в рабочей копии, НЕ закоммичено)

1. **Свои обложки грузились в полном разрешении.**
   Единственный путь без лимита: `MainViewModel.LoadCoverAsync` → `CoverImage.LoadFile(customCover)`.
   Исправлено: теперь `CoverImage.LoadFile(customCover, GameLibraryService.CoverDecodeWidth)`.
   Файл: `ViewModels\MainViewModel.cs`.

2. **Ширина декодирования обложек была по ширине экрана, а не по DPI.**
   Было: 360 / 460 / 540 (по `Screen.PrimaryScreen.Bounds.Width`).
   Стало: `ceil(200 × DpiScale × 1.25)`, clamp 200..720 (карточка 200 DIP × DPI + запас).
   Файл: `Services\GameLibraryService.cs`, метод `ChooseCoverDecodeWidth`.
   - 100% DPI → 250 px, качество не страдает (карточка рендерится ровно 200 px).
   - В Big Picture постер идёт размытым фоном (Opacity 0.5 + Blur 92 + LowQuality), так что малый размер там незаметен.
   - Сборка после правок: 0 ошибок, 0 предупреждений.

3. **Выбранная обложка в Big Picture становилась размытой.**
   Причина: `DropShadowEffect` висел на `Frame`, внутри которого лежит обложка. WPF растеризует элемент с эффектом в битмап до применения `RenderTransform` (`CardScale` в карусели, `GridCardLift` в сетке), поэтому именно выбранная (увеличенная/приподнятая) карточка мылила. От изменения ширины декодирования не зависит — проявлялось и на старой версии.
   Исправлено: свечение вынесено на отдельный `Border x:Name="Glow"` позади обложки, эффект теперь на нём. Оба шаблона — карусель и сетка.
   Файл: `Views\BigPictureWindow.xaml`.

---

## Проблемы ядра лаунчера (очередь на исправление)

### Память / производительность
- [ ] **LibraryStore.Save** — синхронно, `WriteIndented=true`, на каждый сеттер, без блокировки/дебаунса.
  Решение: дебаунс 1–2 с + компактный JSON + одиночный писатель (`lock`).
- [ ] **`new HttpClient` на каждый запрос** в `AchievementIconCache` и `SteamAchievementCatalogService`.
  Решение: один `static HttpClient`.
- [ ] **`JsonSerializerOptions` пересоздаётся** на каждый Save/parse. Решение: `static readonly`.
- [ ] (сделано) Обложки — полное разрешение у своих обложек. См. выше.
- [ ] (сделано) Обложки — неверная эвристика ширины. См. выше.

### Надёжность
- [ ] **`async void` хендлеры (~20)** + `DispatcherUnhandledException` только логирует (`crash.log`), `Handled` не ставится → любой необработанный exception роняет приложение. В `crash.log` уже есть падение `TrayIcon`.
  Решение: `try/catch` в хендлерах или общий helper; либо аккуратно `args.Handled=true`.
- [ ] **~320 catch-блоков**, часть глушит молча. Решение: логировать неожиданные; не глотать `OperationCanceledException`.
- [ ] **Достижения с задержкой / не приходят** (REANIMAL): лаунчер читает `steamcommunity.com/profiles/<id>/stats/<appid>/?xml=1`, а страница кэшируется Steam (5–10 мин, бывает час). Опрос идёт только пока игра запущена.
  Решение (опционально): допрос 1–2 раза после выхода игры; или локальный кэш статистики Steam-клиента (рискованно).

### Поддерживаемость
- [ ] **God-файлы**: `GameLibraryService.cs` 3545 строк, `MainViewModel.cs` 2211, `MainWindow.xaml.cs` 2600+, `MainWindow.xaml` 258 КБ.
  Решение: разбить на `partial`/сервисы; XAML — вынести стили/карточки.

### Решения, которые НЕ трогать
- Обложки грузятся **все разом** (осознанно, по требованию пользователя) — не переводить на ленивую загрузку.

---

## Плагин `Media.catalog.BG` («Медиа каталог БГ», v1.6.1) — утечка памяти

Папка: `%LOCALAPPDATA%\BagaGame\plugins\Media.catalog.BG` (и копия в `...\BagaGame\Plugins`).

Состав:
- `Cache\catalog.tsv.gz` 2.17 МБ → **52 069 записей** (11.2 МБ распакованного текста).
- `Cache\genres.tsv.gz` → 21 046 записей.
- WebView2 (Chromium, `Microsoft.Web.WebView2.*`) — отдельные процессы `msedgewebview2.exe`.
- MonoTorrent + 7z; настройки: rutracker (`rutrackerCookies`, `bb_session`), `downloadFolder=D:\Games`.

Причина роста ОЗУ при прокрутке (подтверждено декомпиляцией):
1. `CoverImageLoader.ToImage` — `BitmapCacheOption.OnLoad` + `Freeze()`, но **без `DecodePixelWidth`** → каждая обложка декодируется в полном разрешении (1–4 МБ на картинку).
2. Список строится в **`UniformGrid` без виртуализации**, рендер инкрементальный (`_rendered` + скролл до низа).
3. `Dictionary<GameCatalogItem, ImageSource> _covers` и `Dictionary<GameCatalogItem, ImageBrush> _coverBrushes` **никогда не вычищаются** при скролле → всё прогруженное остаётся в RAM.
4. `ReadCachedAsync` на деле ничего не кэширует — просто `Http.GetAsync`.

### План фикса плагина
1. `CoverImageLoader.ToImage`: добавить `DecodePixelWidth` (≈360 или DPI-точная; карточка 180 DIP).
2. Выгружать `_covers` / `_coverBrushes` для элементов далеко выше вьюпорта (окно ±2–3 экрана).
3. (опционально) перевод на виртуализацию.

### Как пересобрать
- Исходник получен через `ilspycmd 8.2.0.7535` (глобальный tool) → `%TEMP%\plugin-src\MediaCatalogPlugin\`.
- `ilspycmd <dll> -p -o <dir>` — декомпилирует в проект (csproj + *.cs).
- Сгенерированный csproj ссылается на неверные HintPath — править на:
  - `...\plugins\Media.catalog.BG\*.dll` (MonoTorrent*, WebView2*, ReusableTasks).
  - `BagaGame.PluginApi` → `D:\Лаунчер Игр\BagaGame.PluginApi\bin\Release\net472\BagaGame.PluginApi.dll`.
- Итог для пользователя: **архив на рабочий стол**.

---

## Факты и измерения
- Ядро лаунчера: ~178 МБ (WPF ~100 МБ + обложки). Норма.
- Обложки 21 шт: в 540 px ≈ 37 МБ; после DPI-фикса (250 px) ≈ 8 МБ.
- Экран: 3440×1440, DPI 96 (100%).
- Плагин при открытии/скролле: 350–500 МБ (утечка обложек).

---

## Порядок дальнейших действий
1. Дописать фикс плагина, пересобрать, собрать архив на рабочий стол.
2. Пройтись по списку ядра (начиная с LibraryStore.Save и HttpClient).
3. Закоммитить правки ядра + плагин как часть «обновления лаунчера».
