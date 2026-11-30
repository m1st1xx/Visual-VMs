# Архитектура

WPF, .NET 8 (`net8.0-windows`), без внешних NuGet-пакетов в приложении. Тесты — xunit.

## Файлы

| Файл | Ответственность |
|------|-----------------|
| `src/VisualVMs/KvFile.cs` | Построчный редактор файлов VMware `key = "value"` (.vmx, preferences.ini, inventory.vmls). Сохраняет порядок строк, комментарии, BOM, окончания строк (CRLF/LF по каждой строке). Реализует `INics` для .vmx (`Nics` с MAC и состоянием кабеля, `AddNic`, `RemoveNic`). Хелперы: LAN-сегменты (`Segments`, `EnsureSegment`), библиотека (`RemoveVmListEntry`), `NewPvnId`, `IsPvnId`, `IsSafeValue`. |
| `src/VisualVMs/Model.cs` | Модель схемы (`Platform`, `Scheme`, `VmNode`, `HubNode`, `Nic`, `Edge`), загрузка/сохранение `.vvm` (JSON) с валидацией по платформе, `Topology.Infer` (провода из NIC), `Topology.FreeSegmentName`, MAC-хелперы (`NormMac`, `FormatMac`, `DuplicateMacs`), `AppSettings` (настройки вида). |
| `src/VisualVMs/Hypervisor.cs` | Интерфейсы `IHypervisor` (всё, что окну нужно от платформы) и `INics` (правка адаптеров одной ВМ), `GuestNet` (IP гостя), общие вопросы `ConfirmStop` / `AskHard`. |
| `src/VisualVMs/Vmware.cs` | `Vmware : IHypervisor` — всё общение с VMware: `vmrun`/`vmware.exe`/`vmware-vdiskmanager`, preferences.ini и inventory.vmls с резервной копией, `ApplyAsync` (транзакционная правка нескольких .vmx), `CreateVm`, `GuestIps` (`vmrun getGuestIPAddress`). Статические `Run` (запуск процесса с таймаутом, используется и VirtualBox), `Check`, `Validate`, `SoftStopFailure`. |
| `src/VisualVMs/Vbox.cs` | `Vbox : IHypervisor` — всё общение с VirtualBox через `VBoxManage`; чистые парсеры (`ParseInfo`, `ParseNics`, `ParseRunning`, `ParseVms`, `ParseCreate`, `ParseGuestProps`), `IsIntnetName`, `Blocker`; `VboxNics : INics` — правки адаптеров в памяти → аргументы `modifyvm` и аргументы отката. Подробно: [VIRTUALBOX.md](VIRTUALBOX.md). |
| `src/VisualVMs/MainWindow.xaml(.cs)` | Холст, значки, провода, подписи адаптеров, всплывающее окно ВМ, контекстные меню, режимы мыши, опрос статуса, файлы схем, `last.txt`, меню «Вид». Платформа — `Hv` (по `scheme.Platform`). |
| `src/VisualVMs/CreateVmWindow.xaml(.cs)` | Форма «Создать вм» → `CreateVmRequest`; таблица ОС с типами для VMware и VirtualBox; проверка `Vmware.Validate` с папкой ВМ платформы. |
| `src/VisualVMs/AddVmsWindow.xaml(.cs)` | Список ВМ платформы (имя, путь .vmx / UUID) с галочками и предназначением. |
| `src/VisualVMs/App.xaml(.cs)` | Запуск; `DispatcherUnhandledException` → MessageBox, приложение не падает (если главное окно ещё не загружено — выход). |
| `src/VisualVMs/app.ico`, `tools/make-icon.ps1` | Значок exe и окон (ICO с PNG 16–256 px) и скрипт, который его рисует. |
| `src/VisualVMs/VisualVMs.csproj` | Версия, значок, настройки single-file publish (только при `dotnet publish`). |
| `tests/VisualVMs.Tests/Tests.cs` | Тесты KvFile, Topology, Scheme (обе платформы), парсеров VirtualBox и `VboxNics`, MAC-хелперов, `AppSettings`, `Vmware.Validate/Run/SoftStopFailure`, смоук-тест XAML и значка. |

## Платформы: `IHypervisor`

Одна схема — одна платформа (`Scheme.Platform`: `Vmware` | `VirtualBox`). `MainWindow.Hv` возвращает один из двух статических экземпляров (`Vmware`, `Vbox`) по платформе схемы; все обращения окна к гипервизору идут через него. Общий для обеих платформ код (Infer, рисование, меню, режимы) не знает о платформе, кроме мест: самовосстановление имён сегментов (только VMware), вопрос «ВМ выключена. Включить и открыть окно?» (только VirtualBox), проверка имени прямого соединения `IsIntnetName` (только VirtualBox).

Идентификатор ВМ `VmNode.Id` = `Uuid ?? Path.GetFullPath(Vmx)`: у VMware — полный путь к .vmx, у VirtualBox — UUID. Множество включённых ВМ, удаление дублей в «Добавить вм» и кэш IP построены на `Id`.

Модель NIC общая: `Nic(Index, Type, Net, Mac, Connected)`. `Type == "pvn"` — сегмент (VMware LAN segment по pvnID / VirtualBox intnet по имени), `nat`/`natnetwork` — облако (`IsCloud`), остальное не рисуется. `Index` — номер адаптера платформы (VMware `ethernet0..9`, VirtualBox слот 1…N), имя для интерфейса — `Hv.NicName(i)`.

Правка сети: `Hv.ApplyAsync(List<(VmNode, Action<INics>)>)`. Лямбды окна одинаковы для обеих платформ: VMware передаёт `KvFile` (.vmx в памяти), VirtualBox — `VboxNics`.

## Поток данных

```
настройки ВМ (.vmx / showvminfo) ──┐
имена сегментов (preferences.ini /  ├─► Resync(): await Hv.Read(vm) для всех ВМ, await Hv.Segments(vms)
  list intnets)                    │            │
scheme.vvm (позиции) ──────────────┘            ▼
                     Topology.Infer(vms, hubs, segments) → edges (+ авто-хабы)
                                                │
                                                ▼
                                            Redraw()
```

- **Источник истины для сети — настройки ВМ.** Схема `.vvm` хранит только идентификатор ВМ, предназначение и координаты, плюс хабы (имя + ключ сегмента). Провода никогда не сохраняются — они выводятся.
- `Resync` асинхронный: ВМ читаются параллельно (`Task.WhenAll`); если за это время открыли другую схему, результат отбрасывается. Если платформа не установлена — строка состояния «<платформа> не установлен»; ВМ VirtualBox не читаются, ВМ VMware читаются (только файлы .vmx/preferences.ini). Команды гипервизора (всё, что идёт через `Busy`, и «Создать вм») при неустановленной платформе не запускаются — сообщение «<платформа> не установлен — действие недоступно».
- `Topology.Infer`: NIC `nat`/`natnetwork` → провод к «Интернету». Сегментные NIC группируются по ключу (без учёта регистра): ровно 2 NIC на 2 разных ВМ и нет хаба с этим ключом → прямой провод; иначе — хаб (из схемы или авто-хаб с именем сегмента). `bridged`/`hostonly` и др. не рисуются.
- После каждой операции вызывается `Resync()` — перечитываются все ВМ.

## Рисование и всплывающее окно

- `Redraw` один раз считает `Topology.DuplicateMacs` (MAC совпадает у адаптеров разных ВМ или одной ВМ): у такой ВМ оранжевый «!» с подсказкой.
- Провод пунктирный, если у любого его конца адаптер с `Connected == false` (VMware `ethernetN.startConnected = FALSE`, VirtualBox `cableconnectedN="off"`); в подсказке провода — «(кабель отключён)».
- Подписи адаптеров (меню «Вид», `AppSettings.AdapterLabels`): у каждого провода имя адаптера `Ends[0]` рядом с ВМ, у прямого — и `Ends[1]`; позиция — на расстоянии `min(42, длина·0,4)` от центра значка вдоль провода; рисуются поверх значков, не перехватывают мышь.
- Всплывающее окно ВМ — `ToolTip` (задержка 300 мс, показ до 60 с), содержимое строится в `ToolTipOpening` (`BuildInfo`): заголовок (имя, состояние, у VMware «IP гостя»), строка на адаптер (имя, сеть, MAC, IP, кабель; совпавший MAC — красным). IP гостя — `Hv.GuestIps(vm)`, кэш по `vm.Id` на 10 с; запрос идёт только для включённой ВМ, по завершении открытое окно обновляется.

## Изменение сети: `ApplyAsync(edits)`

VMware (`Vmware.ApplyAsync`):

1. Для каждой ВМ: загрузить vmx, проверить `EditBlocker` (suspended / зашифрована / не UTF-8) → исключение, ничего не меняется.
2. `vmrun list`: включённые ВМ → вопрос `ConfirmStop` «Выключить?». Для каждой `StopSoftThenHard`: `checkToolsState` (10 с); если не `running` — сразу вопрос `AskHard`, иначе `stop soft` (60 с) и при неудаче — тот же вопрос с причиной; кнопка по умолчанию «Нет»; «Нет» отменяет всю операцию (`false`).
3. Перечитать байты всех vmx, применить правки в памяти (ошибка правки, напр. 10 адаптеров, → файлы не тронуты).
4. Сохранить каждую (резервная копия `.vvm.bak` один раз, запись через `.tmp` + `File.Move`). Если запись одной ВМ упала — уже записанные восстанавливаются из исходных байт (всё или ничего), оставшиеся `<vmx>.tmp` удаляются; пути, которые вернуть не удалось, дописываются в текст ошибки.

VirtualBox (`Vbox.ApplyAsync`): `showvminfo` + `Blocker` (saved) → `list runningvms` → `ConfirmStop` → `StopSoftThenHard` (ACPI, до 60 с, затем `AskHard` → poweroff) → снова `showvminfo` → правки `VboxNics` в памяти → один `modifyvm` на ВМ; при ошибке уже изменённые ВМ откатываются `modifyvm` с аргументами отката; имена ВМ, которые откатить не удалось, дописываются в ошибку.

`MainWindow.Apply` после этого делает `await Resync()` и, если был открыт VMware GUI, дописывает предупреждение в строку состояния (не затирая ошибку `Resync`).

Прямое соединение: `Topology.FreeSegmentName("A-B", await Hv.Segments(vms))` → свободное имя → `Hv.EnsureSegment` (VMware дописывает сегмент в preferences.ini и возвращает pvnID; VirtualBox возвращает само имя) → `ApplyAsync` добавляет NIC `pvn` обеим ВМ.

## Формат схемы `.vvm`

JSON, camelCase, enum строкой. VMware:

```json
{
  "version": 1,
  "platform": "Vmware",
  "internet": { "x": 80, "y": 80 },
  "vms": [
    { "vmx": "E:\\VMs\\r1\\r1.vmx", "purpose": "Router", "x": 300, "y": 200 }
  ],
  "hubs": [
    { "name": "lan1", "pvnId": "52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e", "x": 400, "y": 350 }
  ]
}
```

VirtualBox (`uuid` пишется только у ВМ VirtualBox; `vmx` — путь к .vbox, только для информации; `pvnId` хаба — имя внутренней сети):

```json
{
  "version": 1,
  "platform": "VirtualBox",
  "internet": { "x": 80, "y": 80 },
  "vms": [
    { "uuid": "1599ef0f-9c74-4611-9ec3-7da485cbbc04", "vmx": "C:\\Users\\u\\VirtualBox VMs\\probe1\\probe1.vbox", "purpose": "Router", "x": 300, "y": 200 }
  ],
  "hubs": [ { "name": "lan1", "pvnId": "lan1", "x": 400, "y": 350 } ]
}
```

- `platform` нет → `Vmware` (старые схемы); неизвестное значение (строка или число) → `JsonException` (ошибка открытия). `version` остаётся 1.
- `purpose`: `Router` | `Server` | `Client`.
- Файл недоверенный. VMware: отбрасываются `null`-элементы, ВМ без `vmx`, с недопустимыми символами пути, с не полным локальным путём (относительный, `C:a.vmx`, UNC `\\…`/`//…`, `\\?\`) или не на `.vmx`; `uuid` сбрасывается. Хабы: без имени, с `"`/переводом строки в имени или с pvnID не по формату `^([0-9a-f]{2} ){7}[0-9a-f]{2}-([0-9a-f]{2} ){7}[0-9a-f]{2}$`. VirtualBox: ВМ без корректного `uuid` (`Guid.TryParse`) отбрасываются, UUID нормализуется (`Guid.ToString()`, строчные); `vmx`, не являющийся полным локальным путём к `.vbox`, заменяется на `""` (ВМ остаётся); хабы — имя как у VMware, `pvnId` должен проходить `Vbox.IsIntnetName` (не пусто, ≤ 100 символов, не с `-`, без `"`, переводов строк и управляющих символов).
- Сохранение — через `.tmp` + `File.Move`. Путь последней схемы — `%APPDATA%\VisualVMs\last.txt`. Если схема не загружается (при запуске или через «Открыть»), показывается ошибка и открывается новая схема; при запуске `last.txt` удаляется, чтобы ошибка не повторялась.
- ВМ с одинаковым `Id` (VMware — полный путь без учёта регистра, VirtualBox — нормализованный UUID) оставляются один раз (первая запись).
- Хаб: `"auto": true` — создан `Topology.Infer` (не пользователем); пишется только при `true`. `Resync` после чтения без ошибок удаляет авто-хабы, которыми не пользуется ни один адаптер (`Topology.PruneAutoHubs`); хабы «Соединить несколько» и хабы старых схем (без `auto`) не удаляются.
- Новая схема при запуске (нет последней): VMware, если установлен, иначе VirtualBox, если установлен, иначе VMware. «Файл → Новая»: ни одной платформы — VMware (в строке состояния «не установлен»); одна — она; обе — выбор (`Choose`).

## Настройки вида

`%APPDATA%\VisualVMs\settings.json`, например `{"adapterLabels": true}` (`AppSettings`). Любая ошибка чтения → значения по умолчанию; запись через `.tmp` + `File.Move` при переключении «Вид → Подписи адаптеров».

## Режимы мыши (машина состояний `MainWindow.Mode`)

```
Idle ──"Соединить напрямую"──► PickSource ──щелчок по устройству──► Cable ──щелчок по 2-му──► Connect() ──► Idle
Idle ──щелчок по хабу (без перетаскивания)──► Cable
Idle ──"Удалить подключение"──► PickConnection ──щелчок по проводу/хабу──► RemoveEdge/RemoveHub ──► Idle
Idle ──"Удалить вм"──► PickDelete ──отпускание над ВМ──► меню «Убрать со схемы / Удалить с диска» ──► Idle
любой режим ──Esc / ПКМ──► Idle
```

В `Idle`: перетаскивание значков (порог 4 px), двойной щелчок по ВМ — консоль, ПКМ — контекстное меню. Флаг `busy` (`Busy(...)`) блокирует меню и холст на время операции и не даёт закрыть окно; опрос статуса в это время пропускается.

## Обработка ошибок

- Ошибки операций → MessageBox из `Busy`.
- Ошибки чтения ВМ/сегментов при `Resync` → строка состояния.
- `Vmware.Run`: таймаут покрывает и ожидание выхода, и чтение stdout/stderr (дочерние процессы могут унаследовать каналы); если к таймауту сам процесс уже завершился (каналы держит дочерний), результат — его код выхода и прочитанный вывод; иначе убивается только сам процесс (`Kill()`, не дерево — в дереве может быть процесс ВМ).
- Любое необработанное исключение UI-потока → MessageBox, приложение продолжает работу; если главное окно ещё не загружено — после сообщения `Shutdown()`.
