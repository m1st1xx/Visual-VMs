# Взаимодействие с VirtualBox

Поддерживается **VirtualBox 7.0+** (проверено в песочнице на 7.2.22r175245, Windows 10, профиль с кириллическим именем). Версия не проверяется программой. Схема с `"platform": "VirtualBox"` работает только с VirtualBox; одна схема — одна платформа.

Папка установки: реестр `HKLM\SOFTWARE\Oracle\VirtualBox` → `InstallDir`, иначе `C:\Program Files\Oracle\VirtualBox\`. Используются `VBoxManage.exe` (все команды), `VirtualBoxVM.exe` (окно включённой ВМ) и `VirtualBox.exe` (запасной вариант). VirtualBox считается установленным, если есть `VBoxManage.exe`.

Программа **не правит файлы** `.vbox` и настройки VirtualBox напрямую — только через `VBoxManage` (запуск через `Vmware.Run`: UTF-8, таймаут, аргументы через `ArgumentList`). Успех определяется **только по коду выхода**: VBoxManage пишет прогресс `0%...100%` в stderr даже при успехе. Если в выводе ошибки есть `already locked`, к сообщению добавляется «Закройте окно этой ВМ / её настроек в VirtualBox и повторите».

ВМ на схеме определяется по **UUID** (`"uuid"` в `.vvm`); `"vmx"` у ВМ VirtualBox хранит путь к `.vbox` только для информации и обновляется при каждом чтении.

## Команды

| Действие | Команда | Таймаут |
|----------|---------|---------|
| Статус (каждые 3 с) | `list runningvms` → строки `"имя" {uuid}` | 30 с |
| Список ВМ («Добавить вм») | `list vms` → `^"(.*)" \{uuid\}$`, `<inaccessible>` пропускается | 30 с |
| Прочитать ВМ (F5, после операций) | `showvminfo <uuid> --machinereadable`; если он упал — `list vms` (один раз на все ВМ одного чтения, кэш 5 с, `Vbox.ListedName`): UUID указан как `<inaccessible>` → ВМ «недоступна», UUID нет в списке → «не найдена», иначе — ошибка `showvminfo` в строке состояния | 30 с |
| Имена сегментов | `list intnets` → `Name: …` (включая сети выключенных ВМ и стандартную `intnet`) + intnet ВМ схемы | 30 с |
| Папка для новых ВМ | `list systemproperties` → `Default machine folder:` (иначе `%USERPROFILE%\VirtualBox VMs`) | 30 с |
| Включить | `startvm <uuid> --type headless` | 120 с |
| Двойной щелчок, ВМ выключена | вопрос «ВМ выключена. Включить и открыть окно?» → `startvm <uuid> --type gui` | 120 с |
| Двойной щелчок, ВМ включена | `VirtualBoxVM.exe --startvm <uuid> --separate` (без ожидания); если exe нет — `VirtualBox.exe` и подсказка «Откройте ВМ: VirtualBox → Показать» | — |
| Выключить | `controlvm <uuid> acpipowerbutton` → ожидание ухода из `list runningvms` (1 раз/с, до 60 с); при ошибке или таймауте — вопрос о принудительном → `controlvm <uuid> poweroff` → ожидание до 30 с; затем пауза 2 с | 10 с / 60 с / 30 с |
| Изменить сеть | один `modifyvm <uuid> <аргументы…>` на ВМ; при ошибке у уже изменённых ВМ — `modifyvm <uuid> <аргументы отката…>` | 60 с |
| Удалить с диска | вопрос «Удалить … с диска вместе с подключёнными дисками (даже общими с другими ВМ) безвозвратно?»; (если включена) `controlvm poweroff` + ожидание; `unregistervm <uuid> --delete` | 120 с |
| IP гостя (всплывающее окно) | `guestproperty enumerate <uuid>` | 10 с |

Мягкое выключение пробуется всегда (кнопка ACPI работает без Guest Additions; Guest Additions нужны только для IP-адресов).

## showvminfo --machinereadable

Строки `ключ="значение"` или `ключ=значение`; ключ может быть в кавычках (`"SATA-0-0"=…`). В значении в кавычках снимаются экранирования `\\` → `\`, `\"` → `"`, `\n` → перевод строки. При повторе ключа берётся первое значение. Пример (песочница):

```
name="probe1"
CfgFile="C:\\Users\\Администратор\\VirtualBox VMs\\probe1\\probe1.vbox"
VMState="running"
nic1="intnet"
intnet1="probe-seg"
macaddress1="080027499E82"
cableconnected1="on"
nictype1="82540EM"
nic2="nat"
nic3="none"   … nic8="none"
```

| Ключ | Зачем |
|------|-------|
| `name` | имя на схеме |
| `CfgFile` | путь к `.vbox` (пишется в `"vmx"` схемы) |
| `VMState` | `saved` / `aborted-saved` → сеть не меняется: «ВМ в сохранённом состоянии — запустите и выключите её в VirtualBox»; на схеме жёлтая точка (#FFB300) и «сохранена» во всплывающем окне (до F5; как только ВМ видна в `list runningvms`, отметка снимается) |
| `name` = `<inaccessible>` | на всякий случай (`Vbox.Inaccessible`, также `accessible="no"`). VirtualBox 7.2.22 для недоступной ВМ (папку переименовали, VBoxSVC перезапущен) так **не пишет**: `showvminfo` завершается с кодом 1, stdout пуст, в stderr `The object functionality is limited … E_ACCESSDENIED (0x80070005) … LockMachine`; а `list vms` выводит `"<inaccessible>" {uuid}`. Поэтому решение — по `list vms` (см. «Прочитать ВМ»). Недоступная ВМ: красная точка, «недоступна» и «ВМ недоступна (файлы ВМ перемещены или удалены)» во всплывающем окне, адаптеры очищаются (старые провода не рисуются) |
| `nicN` (ровно `^nic\d+$`, по возрастанию N) | тип адаптера; `none` — слота нет |
| `intnetN`, `nat-networkN`, `bridgeadapterN`, `hostonlyadapterN` | сеть адаптера |
| `macaddressN` | MAC (всплывающее окно, проверка совпадений) |
| `cableconnectedN` | `off` → кабель отключён (пунктирный провод) |
| `nictypeN` | копируется в новый адаптер |

## Сопоставление с моделью (`Vbox.ParseNics`)

| `nicN` | `Nic.Type` | `Nic.Net` | На схеме |
|--------|-----------|-----------|----------|
| `intnet` | `pvn` | `intnetN` | провод/сегмент (как LAN-сегмент VMware) |
| `nat` | `nat` | — | провод к «Интернету» |
| `natnetwork` | `natnetwork` | `nat-networkN` | провод к «Интернету» |
| `bridged` | `bridged` | `bridgeadapterN` | не рисуется |
| `hostonly`, `hostonlynet` | `hostonly` | `hostonlyadapterN` | не рисуется |
| `null` | `null` | — | не рисуется |
| `none` | — | — | адаптера нет |

`Nic.Index` = номер слота VirtualBox (1…8, на ICH9 больше), имя в интерфейсе — «Адаптер N». Хаб схемы (`HubNode.PvnId`, JSON `pvnId`) у VirtualBox хранит имя внутренней сети.

## Изменение адаптеров (`VboxNics`)

Правки собираются в памяти на копии значений `showvminfo` (ошибка правки → ничего не меняется), затем применяются одним `modifyvm` на ВМ.

- **Добавить**: первый слот с `nicN="none"`; если свободных нет — «Все адаптеры ВМ заняты». Аргументы: `--nicN intnet --intnetN <имя>` (или `--nicN nat`), `--cable-connectedN on`, и `--nic-typeN <тип первого включённого адаптера>`, если он есть.
- **Удалить**: `--nicN none`.
- **Откат** (записывается при первом касании слота): `--nicN <было>` + `--intnetN <имя>` (для intnet) / `--nat-networkN <имя>` (для natnetwork) + `--cable-connectedN <было>` (если не было: `on`, для слота `none` — ничего) + `--nic-typeN <было>` (если было). Так и у слота, который был `none`, возвращаются кабель и тип адаптера, изменённые «Добавить».

Флаги `modifyvm` с дефисом: `--cable-connected<N>`, `--nic-type<N>`, `--nat-network<N>`, `--tpm-type`, `--mac-address<N>`; без дефиса: `--nic<N>`, `--intnet<N>`, `--graphicscontroller`, `--firmware`, `--ioapic`, `--vram`, `--memory`, `--cpus` (проверено в песочнице).

Порядок `ApplyAsync`: `showvminfo` каждой ВМ + проверка сохранённого состояния → `list runningvms` → вопрос «Выключить и применить?» → выключение → снова `showvminfo` → правки в памяти → `modifyvm` по одной ВМ; при ошибке уже изменённые ВМ откатываются, ВМ, которые откатить не удалось, дописываются в текст ошибки.

## Создание ВМ

Проверка `Vbox.Validate`: имя только из `[ ()-.0-9A-Za-z_]` и U+00A0…U+D7AF (в т.ч. кириллица), не с `.`/`-` в начале — иначе VirtualBox заменил бы символы на `_` в имени папки/файла (`sanitiseMachineFilename`), и папка разошлась бы с именем: «Для VirtualBox имя может содержать только буквы, цифры, пробел, ( ) - . _ …»; затем общие проверки `Vmware.Validate` (папка `<Default machine folder>\<имя>` пуста или не существует, ISO есть, ОЗУ/ядра/диск).

1. `createvm --name <имя> --ostype <тип> --register --uuid <новый GUID>` (UUID генерирует программа, откат не зависит от разбора вывода). Путь к `.vbox` — из `Settings file: '…'`, иначе `showvminfo` → `CfgFile`. Папка ВМ = папка `.vbox` (та, что реально выбрал VirtualBox).
2. `modifyvm <uuid> --memory <МБ> --cpus <N> --ioapic on --vram 128 --graphicscontroller <vboxsvga для Windows*, иначе vmsvga> --boot1 dvd --boot2 disk --boot3 none --boot4 none --nic1 nat --cable-connected1 on`; для `Windows11_64` ещё `--firmware efi --tpm-type 2.0` (Secure Boot не включается).
3. `createmedium disk --filename <папка>\<имя>.vdi --size <ГБ*1024> --format VDI`
4. `storagectl <uuid> --name SATA --add sata --controller IntelAhci --portcount 2 --bootable on`
5. `storageattach <uuid> --storagectl SATA --port 0 --device 0 --type hdd --medium <vdi>`
6. `storageattach <uuid> --storagectl SATA --port 1 --device 0 --type dvddrive --medium <iso>`
7. Ошибка на любом шаге (включая 1) → (без потери исходной ошибки) `unregistervm <uuid> --delete`, `closemedium disk <vdi> --delete` (если файл остался), удаление папки ВМ — только если в ней не осталось ни одного файла (пустые подпапки вроде `Logs` допустимы) и это не папка `<имя>`, существовавшая до создания (`Vbox.RollbackDeletes`). Если пустая папка `<имя>` была до создания, `unregistervm --delete` её удаляет — откат создаёт её заново. Проверено в песочнице: битый ISO → `storageattach` падает → откат.

Типы ОС: Debian → `Debian_64`, Ubuntu → `Ubuntu_64`, Другой Linux → `Linux_64`, Windows 10 → `Windows10_64`, Windows 11 → `Windows11_64`, Windows Server → `Windows2019_64`, Другая → `Other_64`.

## IP-адреса гостя

`guestproperty enumerate <uuid>` (без шаблона). Разбираются оба формата строк: старый `Name: <ключ>, value: <значение>, timestamp: …` и 7.x `  /<ключ> = '<значение>' @ …`. IP адаптера: `/VirtualBox/GuestInfo/Net/<i>/MAC` → `/VirtualBox/GuestInfo/Net/<i>/V4/IP`, сопоставление с адаптером ВМ по MAC. Нет `/VirtualBox/GuestAdd/Version` → «нет Guest Additions»; Guest Additions есть, но адресов нет → «Guest Additions ещё не сообщили адреса». Формат 7.x с установленными Guest Additions в песочнице не проверен (без свойств выводится `No properties found.`, код 0).

## Резервные копии

Программа своих копий не делает: файлы VirtualBox меняет сам VirtualBox, и он хранит предыдущую версию настроек ВМ в `<ВМ>.vbox-prev`.

## Ограничения

- **`unregistervm --delete` удаляет все диски, подключённые к ВМ, даже общие с другими ВМ** (и файлы настроек, логи). ISO-образ не удаляется.
- Имена внутренних сетей в VirtualBox **чувствительны к регистру**, а программа сравнивает их без учёта регистра (`LAB` и `lab` для неё — один сегмент).
- Имя сегмента: не пустое, не длиннее 100 символов, без `"`, переводов строк, управляющих символов и не с `-` в начале (`Vbox.IsIntnetName`; так же проверяется `pvnId` хаба при загрузке схемы). «Соединить несколько» дополнительно запрещает `|`. Имя прямого соединения `имя1-имя2`, не прошедшее `IsIntnetName`, — ошибка «Имя сегмента слишком длинное/недопустимо».
- Разбор вывода `VBoxManage` рассчитан на английский текст (`Settings file:`, `Default machine folder:`, `Name:`); на русской Windows 10 VBoxManage 7.2.22 выводил английский текст.
- TPM ВМ в `showvminfo --machinereadable` не виден (он только в `.vbox`), программа его не читает.
- Отметка «сохранена» обновляется при чтении ВМ (F5, после операций), а не каждые 3 с.
- Пока открыто окно ВМ или её настроек в VirtualBox, `modifyvm` может упасть с `already locked` — программа подсказывает закрыть окно.
- Старые сборки программы (1.0.0) открывают схему VirtualBox пустой: они не знают `uuid` и отбрасывают ВМ без пути к `.vmx`.
- Bridged / host-only / NAT network создаются только в VirtualBox; NAT network рисуется проводом к «Интернету».
- После отката неудачного соединения VirtualBox оставляет имя внутренней сети на отключённом адаптере (`--nicN none` не стирает `intnetN`), и `list intnets` продолжает его выводить. Поэтому следующая попытка соединить те же ВМ получает имя `<a>-<b>-2` (`Topology.FreeSegmentName`). Работе это не мешает; код это не исправляет.
