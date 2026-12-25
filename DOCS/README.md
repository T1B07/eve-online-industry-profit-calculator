# EVE: анализ прибыли чертежей и контрактов (The Forge / Jita)

Консольная программа. Считает прибыль производства по чертежам, ищет выгодные публичные контракты региона The Forge (`10000002`) и рисует схему производства предметов.

Подробности по каждой функции: файл `<Имя_функции>.md`.

## Запуск

`Main` показывает меню, один раз готовит данные чертежей (`Prepare_blueprints`, время после добавления кеша нужно замерить заново) и запускает режим:

| Ввод | Режим | Что делает | Время |
|------|-------|------------|-------|
| `1` | `Run_contracts` | Ищет выгодные контракты, пишет 4 файла и `contracts_view.json` в `Data/Debug` | ~175 с |
| `2` | `Run_items` | Берёт список чертежей из буфера обмена, считает прибыль | доли секунды |
| `3` | `Run_graph` | Строит схему производства (HTML-страница) и открывает её в браузере | замерить |

Режим 3 не готовит чертежи (`Prepare_blueprints` не вызывается). Режим 2 работает только в Windows (буфер обмена, `[STAThread]`). Цены рынка кешируются в SQLite (`Data/market.db`): снимок младше 60 минут читается из базы, иначе рынок скачивается заново и сохраняется новым снимком. Остальные данные (SDE, контракты, предметы контрактов) кеша не имеют и грузятся при каждом запуске.

## Схема

```
Prepare_blueprints:
  Extract_materials ─┐
  Extract_skills ────┼─► Get_prices ─► Get_blueprints ─► blueprints
                     └──────────────────┘

Load_market (один раз за запуск, кеш SQLite):
  снимок в market.db младше 60 мин ─► Read_snapshot
  иначе ─► Download_market ─► Save_snapshot
  читают через Read_region_prices: Get_prices, Get_blueprints, Calc_contract_profit

Run_contracts (blueprints):
  Get_contracts ─► Filter_by_blacklist ─┬─► Get_contract_items ─┐
                                        └─► Get_auction_bids ───┴─► Calc_contract_profit ─► Filter_contracts

Write_contracts_view (в конце Run_contracts) ─► contracts_view.json

Run_items (blueprints):
  буфер обмена ─► Analyze_item_list (внутри Parse_items) ─► items_analysis.json

Просмотр: contracts_view.json и items_analysis.json перетаскиваются
  в браузер на страницу схемы (вкладка «Анализ», см. Analysis_panel.md)

Run_graph:
  Build_production_graph ─► Render_production_graph ─► production_graph.html
    (Calc_tiers, Read_origins, Load_market, Read_adjusted_prices, Read_taxes)
```

## Функции

### Точка входа и режимы

| Функция | Назначение |
|---------|------------|
| `Main` | Меню, вызов `Prepare_blueprints` и выбранного режима |
| `Prepare_blueprints` | Цепочка `Extract_materials → Extract_skills → Get_prices → Get_blueprints` |
| `Run_contracts` | Цепочка контрактов, итог в `Data/Debug/*.json` |
| `Run_items` | Читает буфер, вызывает `Analyze_item_list` (с `Is_debug`), пишет `items_analysis.json` |
| `Run_graph` | Режим 3: собирает данные схемы, пишет HTML и открывает его |

### Подготовка данных о чертежах

| Функция | Вход → выход | Время |
|---------|--------------|-------|
| `Extract_materials` | SDE → материалы (`id`, `name`, цены = 0) | 1,4 с |
| `Extract_skills` | SDE + `alpha_levels.json` → навыки с `alpha_level` | 0,5 с |
| `Get_prices` | материалы → `buy`, `sell` (из снимка рынка), `adjusted` (ESI) | замерить |
| `Get_blueprints` | материалы + навыки → прибыль чертежа за 1 прогон, `is_alpha`, `is_inaccurate`; цены продукции из снимка рынка | замерить |

### Цены рынка (кеш)

| Функция | Что делает |
|---------|------------|
| `Read_region_prices` | Отдаёт `buy` и `sell` для нужных предметов из снимка рынка (`Load_market`) |
| `Load_market` | Один раз за запуск выбирает источник цен: свежий снимок из `market.db` (младше 60 мин, `Price_max_age_minutes`) или новая загрузка. Результат держит в памяти (`Market_memo`) |
| `Download_market` | Скачивает все ордера региона, считает лучшие `buy` (макс.) и `sell` (мин.) по каждому предмету; возвращает признак полноты загрузки |
| `Save_snapshot` | Записывает цены новым снимком в `market.db`; вызывается только после полной загрузки |

Для чтения цен внешним кодом: `Read_region_prices` (выбирает нужные предметы из снимка). Вспомогательные: `Read_last_snapshot` (id и время последнего снимка), `Read_snapshot` (цены снимка), `Merge_orders_page` (разбор страницы ордеров).

### Схема производства (режим 3)

| Функция | Что делает |
|---------|------------|
| `Build_production_graph` | Предметы (ярус, происхождение, цены), рецепты, ставки налогов; пишет `production_graph.json` и `raw_groups.json` при `Is_debug` |
| `Calc_tiers` | Ярус = длина самой длинной цепочки от входных предметов |
| `Read_origins` | Читает `Data/STATIC/origins.json` (группа/категория → область происхождения) |
| `Render_production_graph` | Подставляет данные в шаблон `Graph_template` и пишет `production_graph.html` |

Вспомогательные: `Read_type_groups`, `Read_groups`, `Read_names`, `Read_en_name` (чтение групп и категорий SDE), `Read_adjusted_prices` (adjusted-цены ESI), `Merge_orders_page` (разбор страницы ордеров). Страница схемы описана в `Graph_viewer.md`: раскладка плитками, фокус при раскрытии, метки α/Ω, цены и налоги. Вкладка «Анализ» (контракты и список предметов из файлов) описана в `Analysis_panel.md`.

### Контракты

| Функция | Что делает | Время |
|---------|------------|-------|
| `Get_contracts` | Все открытые публичные контракты (ESI отдаёт максимум 35 000) | 1,9 с |
| `Filter_by_blacklist` | Убирает `contract_id` из `blacklist.json` | 0,3 с |
| `Get_contract_items` | Предметы каждого контракта (по запросу на контракт, самая долгая) | 149 с |
| `Get_auction_bids` | `price = max(start_price, макс. ставка)` для аукционов | 4,0 с |
| `Write_contracts_view` | Пишет `contracts_view.json` (списки, предметы контрактов, прибыль за прогон) для вкладки «Анализ» | замерить |
| `Calc_contract_profit` | `profit_now/tomorrow`, `requested_cost`, `is_inaccurate`; цены запрашиваемых предметов из снимка рынка | замерить |
| `Filter_contracts` | Оставляет выгодные, добавляет имена создателей, 4 отсортированных списка | 9,4 с |

### Список предметов

| Функция | Что делает |
|---------|------------|
| `Parse_items` | Разбирает текст из игры в записи: полный формат (≥5 колонок) и короткий (только названия, `*` = копия); ошибки уходят в `unmatched`, см. `Parse_items.md` |
| `Analyze_item_list` | Сопоставляет чертежи по названию, считает прибыль, формирует `items`, `alpha`, `unmatched`, `totals` |

## Ключевые формулы

```
Get_blueprints:
  mat_sell        = Σ quantity × sell материала
  prod_tax        = Σ(quantity × adjusted) × Σ(ставки production) / 100
  profit_now      = buy  × batch − (buy  × SellTax/100 × batch + prod_tax + mat_sell)
  profit_tomorrow = sell × batch − (sell × (SellTax+BrokerFee)/100 × batch + prod_tax + mat_sell)

Схема производства (Graph_viewer):
  sell (выручка)     = buy_ордер × (1 − SellTax/100)
  buy (стоимость)    = sell_ордер
  произв. за 1 шт    = (Σ q × buy материала + Σ q × adjusted × Σ(production)/100) / выход рецепта

Контракты:
  profit_*   = Σ profit_*_чертежа × quantity × runs   (только положительные вклады)
  net_*      = profit_* − price − requested_cost       (Filter_contracts)
  runs       = runs копии (мин. 1) или 5 для оригинала (Original_runs)
```

- «Сейчас» = продажа на buy-ордер, «завтра» = выставление на sell-ордер.
- `is_inaccurate = true`: оценка ненадёжна (нет цен материалов, нельзя оценить запрашиваемый предмет, не получены ставки). Такие записи не удаляются, а сортируются после точных.

## Файлы данных

| Файл | Кто читает | Обязателен |
|------|------------|------------|
| `Data/SDE/types.jsonl`, `blueprints.jsonl` | Extract_*, Get_blueprints | Нет, скачиваются автоматически (`Allow_download`) |
| `Data/STATIC/taxes.json` | Get_blueprints, Build_production_graph | Для режимов 1 и 2 **да** (`FileNotFoundException`); в режиме 3 нет, без него налоги = 0 и `WARNING` |
| `Data/STATIC/origins.json` | Read_origins | Нет, без него все входные предметы в области `Прочее` |
| `Data/SDE/groups.jsonl`, `categories.jsonl` | Build_production_graph | Нет, скачиваются; без них группы пустые |
| `Data/STATIC/alpha_levels.json` | Extract_skills, Build_production_graph | Нет, без него `alpha_level = 0`, в схеме нет меток α/Ω |
| `Data/STATIC/blacklist.json` | Filter_by_blacklist | Нет, без него фильтрации нет |
| `Data/market.db` | Load_market | Нет, создаётся автоматически; снимки не удаляются, там копится история рынка |
| `Data/Debug/*.json` | Выходные файлы при `Is_debug = true`; в режиме 3 это `production_graph.json`, `raw_groups.json` (перезаписывается при каждом запуске) | — |
| `Data/Debug/contracts_view.json` | Вкладка «Анализ» (перетаскивается в браузер) | — |
| `Data/Debug/items_analysis.json` | Вкладка «Анализ» (перетаскивается в браузер) | — |
| `Data/Debug/production_graph.html` | Страница схемы, пишется всегда в режиме 3 | — |

Файлы в `STATIC` заполняются вручную. Чтобы обновить SDE, удалите файлы из `Data/SDE`. Чтобы принудительно обновить цены, удалите `Data/market.db` (вместе с историей) или подождите, пока последний снимок станет старше 60 минут.

## Общие соглашения

- Каждая функция возвращает новый объект, входные данные не меняются.
- Параметр `Is_debug = false`: данные только возвращаются, `true`: пишутся в `Data/Debug`.
- Запросы к ESI повторяются при ошибках, на 429 функции ждут `Retry-After`. Сбои выводятся в консоль как `WARNING`.
- Кеш цен: если загрузка рынка прошла не полностью, снимок не сохраняется; берётся последний снимок из базы (даже старше 60 мин) с `WARNING`, а при пустой базе используются частично скачанные цены.
- `Is_debug` на запись в `market.db` не влияет: снимки пишутся всегда.
- Зависимость: пакет `Microsoft.Data.Sqlite` версии 8.x (для net8.0).