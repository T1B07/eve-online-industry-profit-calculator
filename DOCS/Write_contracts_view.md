# Write_contracts_view

Пишет `Data/Debug/contracts_view.json`: данные для вкладки «Анализ» на странице схемы (см. `Analysis_panel.md`).

## Сигнатура

```
void Write_contracts_view(JsonObject lists, JsonObject contract_items, JsonArray blueprints)
```

Вызывается в конце `Run_contracts`, всегда (независимо от `Is_debug`). Параметры:

| Параметр | Что это |
|----------|---------|
| `lists` | Результат `Filter_contracts`: четыре списка контрактов |
| `contract_items` | Предметы контрактов из `Get_contract_items` |
| `blueprints` | Чертежи из `Prepare_blueprints` (прибыль за 1 прогон) |

## Что делает функция

1. Собирает `contract_id` из всех четырёх списков.
2. Для каждого контракта берёт его предметы и находит названия в `types.jsonl` (`Read_types`); при отсутствии названия пишет `Type <id>`.
3. Для предметов, которые контракт отдаёт (`is_included = true`) и которые являются чертежами, добавляет прибыль за 1 прогон из `blueprints`.
4. Пишет файл через `Write_debug` и выводит в консоль `contracts view: N contracts, file ...`.

## Формат файла

```
{
  created_at: unix-время,
  original_runs: 5,
  lists: { auction_profit_now, auction_profit_tomorrow,
           item_exchange_profit_now, item_exchange_profit_tomorrow },
  items: { "<contract_id>": [ предмет, ... ] }
}
```

`lists` — те же списки, что вернул `Filter_contracts`. Предмет контракта:

| Поле | Значение |
|------|----------|
| `type_id`, `name` | Тип и название |
| `quantity`, `runs` | Количество и число прогонов копии |
| `is_copy` | Копия чертежа (`is_blueprint_copy`) |
| `is_included` | `true`: контракт отдаёт предмет; `false`: владелец контракта запрашивает его у покупателя |
| `profit_now`, `profit_tomorrow` | Прибыль за 1 прогон чертежа (только у отдаваемых чертежей) |
| `is_inaccurate` | Оценка ненадёжна (только у отдаваемых чертежей) |

Вклад предмета в контракт: `прибыль за прогон × quantity × runs`, где для копии `runs = max(runs, 1)`, для оригинала `original_runs` (`Original_runs` = 5). Считает страница, в файле итогов по предметам нет.
