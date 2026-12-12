# CLEANUP-PLAN — вырезать лишнее + добить фиксы

Решения Заката (июль 2026). Делать **чистым заходом**, каждую подсистему — отдельно,
после каждой `dotnet build -c Release` + прогон `tools\smoke.ps1` и `tools\test-launchers.ps1`.

> **СТАТУС (2026-07-28): раздел «Вырезать» — ВЫПОЛНЕН полностью (все 6 подсистем).**
> Build 0 ошибок / 0 предупреждений; `smoke.ps1` (переписан на синтетический
> manifest, junction-only) и `test-launchers.ps1` зелёные; реальный apply даёт
> чистый Run.bat (только junction `/J`, без cmdow/schtasks/sc). `LinkerSettings`
> вынесен в `LinkerSettings.cs`, `RecipeStore.cs` и `PackageBuilder.cs` удалены.
> RAGE MP оставлен рабочим (share по умолчанию `\\SERVER\RAGEMP`). Доки
> (README/GUIDE) и `live_cycle_test.ps1` подчищены. Раздел «Добить фиксы» — НЕ трогали.

## Вырезать (по решению Заката)

1. **Рецепты/шаблоны** — `RecipeStore.cs` (весь файл); в `Cli.cs` блоки
   `--save-recipe / --list-recipes / --update-recipes / --apply-recipe` + из KnownFlags;
   в `Form1.cs` вкладка ④ «Шаблоны» и хендлеры `CreateRecipeFromPackage / ApplyRecipe /
   OpenRecipesFolder / UpdateRecipesFromShared / PlatformSaveAsRecipe`; из `LinkerSettings`
   поле `SharedRecipesPath`.
2. **ClientResources / SharedResources** — из `AppProfile` (`ClientResourcesRoot`,
   `SharedResourcesRoot`), из `AutoBuildRequest`; поля GUI `_clientResources`/`_sharedResources`
   и панель «Дополнительно — клубные ресурсы»; из генерации Run.bat блок cmdow-скрытия
   (`AppendClientResourcesBootstrap`); учесть RAGE MP спец-правило (использует SharedResources).
3. **Tasks + Services** — `OperationMode.Tasks/Services`; в `PortableEngine` циклы + методы
   `RegisterTask`/`ConfigureService`/`*SelfHeal`; в `Models` `TaskRule`/`ServiceRule` и поля
   `Profile.Tasks/Services`; из `InspectProfile` их проверки; из help-строки режимов.
4. **Symlink `/D` + Hardlink `/H`** — оставить только `LinkKind.Junction`. Правки в
   `PortableEngine.CreateLink` (switch), `PackageBuilder` (парсинг mklink /D /H),
   `AppendLinkSelfHeal`. **ВНИМАНИЕ:** `smoke.ps1` шаг «mklink Kind J/D/H» и «plan 3 ссылки»
   — переписать под junction-only.
5. **`--pack`** — блок в `Cli.cs` + из KnownFlags; `PackageBuilder.Build` (проверить, что
   больше нигде не зовётся). **ВНИМАНИЕ:** `smoke.ps1` весь на `--pack` — переписать тест
   под `--auto-folder` или синтетический манифест.
6. **Dev-утилиты** — `--render-ui / --render-icon / --make-ico` из `Program.cs`; методы
   `Form1.SelectTabForRender / DevForceHoverForRender / RenderIconStripForDev / WriteIcoFile`.
   (Иконка уже вшита в exe — регенерация не нужна.)

## Оставить (решение Заката)

- Снимок/дельта (Способ А) — **сделать основным/рекомендованным** (точнее Способа В: берёт
  ровно дельту установщика, без угадывания по имени → меньше ложных срабатываний).
- Ядро: авто-сборка, apply/verify/plan, junction+Run.bat self-heal, reg (платформа+игра,
  ③ Игры и reg), спец-правила 18 платформ, SafeMode, ④ Библиотека, Electron self-update fix.

## Добить фиксы (не критично, потому отложено)

- ✅ **[СДЕЛАНО 2026-07-28] Documents-сейвы игр** — scope `Documents\My Games\<игра>`
  (Microsoft-стандарт, там всегда данные игр, не личное). Discovery сканирует My Games,
  `MapPortableTarget` маппит в `{portableRoot}\MyGames\<игра>`, `IsDangerousSourceRoot`
  пропускает подпапку My Games (но не сам Documents). Проверено: игра ловится, личная
  `Documents\<то же имя>` НЕ трогается, регрессия чистая. Прямой `Documents\<игра>` (OpenTTD)
  НЕ покрыт намеренно — там риск личных файлов; отдельно, если понадобится.
- ✅ **[СДЕЛАНО 2026-07-28] Reg-дельта тащит чужие ключи** — корень: discovery/дельта не
  пропускала junction-папки уже собранных пакетов, их имя утекало в токены и тянуло чужой
  reg (junction `C:\Program Files\OpenTTD` давал токен «openttd» в пакете Notepad++). Фикс:
  `DiscoverRelatedDirectories` и `DetectChangedDirectories` пропускают reparse-точки
  (`IsReparsePoint`). Проверено синтетикой + харнесс-сценарий.
- ✅ **[СДЕЛАНО 2026-07-28] Squirrel-лаунчеры** (GitHub Desktop/Discord/Slack:
  `%LOCALAPPDATA%\<app>\app-VERSION\`) — джанкшнить корень МОЖНО (Squirrel обновляется
  внутри, не сносит корень как electron-builder). Проблема была в выборе лаунчера: брал
  версионный `app-<версия>\<app>.exe` (ломается при апдейте). Фикс: `ScoreLauncher` штрафует
  exe в папке `app-<цифра>` (−70) → побеждает стабильный root-стаб. Проверено на реальном
  GitHub Desktop + харнесс-сценарий.

## Уже сделано в сессии (8 фиксов)

Desktop-цель junction; выбор лаунчера pending/updater exe; краш ZIP на Attributes;
reg-токен «updater»; Run.bat без чужих платформ-слов (условный PortablePreRun);
self-update Electron не джанкшним `Local\Programs\<app>` (проверено на Obsidian);
скорер лаунчера штрафует CLI (7z.exe vs 7zFM.exe, PE-субсистема);
**token word-boundary matching** (itch больше не цепляет Twitch/WitchIt).
Мигрированы 03_Portable_Packages Run.cmd→Run.bat. GUI-сборка Способ А+В проверена вживую.
