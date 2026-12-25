# Build_production_graph

Собирает данные для схемы производства: предметы с ярусами, происхождением и ценами, рецепты производства, ставки налогов.

## Сигнатура

```
JsonObject Build_production_graph(bool Is_debug = false, bool Allow_download = true)
```

| Параметр | Назначение |
|----------|------------|
| `Is_debug` | `true`: пишет `production_graph.json` и `raw_groups.json` в `Data/Debug` |
| `Allow_download` | Разрешает докачать недостающие файлы SDE |

## Что делает функция

1. `Ensure_sde`: `types.jsonl`, `blueprints.jsonl`. Файлы `groups.jsonl` и `categories.jsonl` грузятся отдельно: если их нет и скачать нельзя, выводится `WARNING`, группы и категории остаются пустыми.
2. `Read_manufacturing` читает чертежи производства. Берутся только опубликованные продукты с названием; материалы фильтруются так же.
3. По первому рецепту каждого продукта `Calc_tiers` считает ярус.
4. Предмет без рецепта производства считается входным. Его происхождение определяет `Read_origins`: сначала по названию группы, затем по названию категории, иначе `Прочее`.
5. Цены: `Load_market` (кеш SQLite) даёт `buy` и `sell`, `Read_adjusted_prices` даёт `adjusted` (ESI).
6. Ставки из `Data/STATIC/taxes.json` (`Read_taxes`): налог производства (сумма ставок `production`, только если adjusted-цены загрузились) и налог продажи (`Sell Tax`). Если файла нет, налоги равны 0 и выводится `WARNING`.

## Результат

```
{
  items:   [{id, name, group, category, tier, origin, buy, sell, adjusted}],
  recipes: [{blueprint, blueprint_name, activity, product, quantity, alpha, materials:[{id, quantity}]}],
  origins: [названия групп происхождения],
  prices_at: время снимка цен (Unix, секунды),
  alpha_known: true, если найден alpha_levels.json,
  taxes:   {production, sell}
}
```

- `alpha` у рецепта: `true`, если все навыки чертежа укладываются в `alpha_levels.json` (`Read_alpha_levels`): уровень альфы больше 0 и не меньше требуемого. Чертёж без навыков получает `true`. Если файла нет, выводится `WARNING`, `alpha_known = false`, а `alpha` у всех рецептов `false`.
- `origin` заполнено только у входных предметов, у остальных пустая строка.
- `buy` и `sell` в терминах ESI: `buy` = максимальный buy-ордер, `sell` = минимальный sell-ордер; 0, если ордеров нет.
- У предмета может быть несколько рецептов (`recipes` содержит все); ярус считается по первому.

## Отладочный отчёт `raw_groups.json`

По каждой комбинации группа/категория/происхождение входных предметов: `group`, `category`, `origin`, `count`, `examples` (до 3 названий). Файл перезаписывается при каждом запуске, править его бесполезно. Новые группы нужно добавлять в `Data/STATIC/origins.json`.

## Вспомогательные функции

| Функция | Что делает |
|---------|------------|
| `Read_type_groups` | `type_id → group_id` из `types.jsonl` для нужных предметов |
| `Read_groups` | `group_id → (название, category_id)` из `groups.jsonl` |
| `Read_names` | `id → английское название` (используется для категорий) |
| `Read_en_name` | Достаёт `name.en` из строки SDE, пусто если нет |
| `Read_origins` | Читает `Data/STATIC/origins.json` (см. `Read_origins.md`) |
| `Calc_tiers` | Ярусы предметов (см. `Calc_tiers.md`) |

## Используемые данные

`Data/SDE/types.jsonl`, `blueprints.jsonl`, `groups.jsonl`, `categories.jsonl`, `Data/STATIC/origins.json`, `taxes.json`, `alpha_levels.json`, `Data/market.db`, ESI `markets/prices/`.
