# Read_region_prices

Отдаёт цены нужных предметов из снимка рынка региона The Forge.

## Сигнатура

```
Dictionary<int, (double Buy, double Sell)> Read_region_prices(HttpClient http, HashSet<int> wanted)
```

| Параметр | Назначение |
|----------|------------|
| `http` | Клиент ESI, передаётся в `Load_market` |
| `wanted` | Идентификаторы предметов, цены которых нужны |

Вызывает `Load_market` (снимок из кеша или новая загрузка) и возвращает только записи для `wanted`. Предметы без ордеров в результат не попадают. Используется в `Get_prices`, `Get_blueprints`, `Calc_contract_profit`.

`Buy` = максимальная цена buy-ордера, `Sell` = минимальная цена sell-ордера (0, если их нет).
