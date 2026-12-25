# EVE Online Industry & Contract Profit Calculator

Калькулятор прибыли производства по чертежам и поиск выгодных публичных контрактов в EVE Online (The Forge / Jita). Консольная программа на C# (.NET 8, Windows).

EVE Online blueprint (BPO/BPC) manufacturing profit calculator, public contract scanner and production chain graph, built on ESI and SDE.

## Возможности

- поиск выгодных контрактов с чертежами
- расчёт прибыли по списку чертежей из буфера обмена
- схема производственных цепочек в виде HTML-страницы

## Запуск

Нужны Windows и .NET 8 SDK. В PowerShell из папки проекта:

```powershell
New-Item -ItemType Directory -Force Data
Copy-Item STATIC Data -Recurse -Force
dotnet run
```

SDE скачивается автоматически при первом запуске.

## Документация

[DOCS/README.md](DOCS/README.md)

## Legal

EVE Online and all related logos and designs are trademarks of CCP hf. This project is not affiliated with or endorsed by CCP hf.
