# Get_blueprints

Считает прибыль производства по каждому чертежу за один прогон: выручка от продукта минус налоги и стоимость материалов.

## Сигнатура

```
JsonArray Get_blueprints(
    JsonArray materials,
    JsonArray skills,
    bool Is_debug = false,
    bool Allow_download = true)
```

| Параметр | Откуда | Назначение |
|----------|--------|------------|
| `materials` | `Get_prices` | Материалы с ценами |
| `skills` | `Extract_skills` | Навыки с уровнями Alpha |
| `Is_debug` | вызывающий код | `false` по умолчанию: данные только возвращаются. `true`: результат пишется в `Data/Debug/blueprints.json` |
| `Allow_download` | вызывающий код | `true` по умолчанию: недостающие файлы SDE скачиваются из сети |

Возвращает новый `JsonArray`. Сама функция результат не кеширует, цены продуктов берутся из снимка рынка (`Read_region_prices`, `Load_market`).

## Что делает функция

1. Читает налоги из `Data/STATIC/taxes.json`.
2. Читает из SDE чертежи с производством. Для каждого берётся первый продукт и его количество за прогон (`batch`).
3. Оставляет чертежи с опубликованным продуктом.
4. Получает цены продуктов из снимка рынка региона The Forge: максимальный buy и минимальный sell. Снимок уже загружен на этапе `Get_prices`, поэтому повторной загрузки ордеров нет.
5. Для каждого чертежа считает затраты, налоги, прибыль и признаки `is_alpha` и `is_inaccurate`.

## Формулы

```
mat_sell      = Σ quantity × sell материала
prod_tax      = Σ(quantity × adjusted материала) × (сумма всех ставок блока "production") / 100

profit_now      = buy  × batch − (buy  × SellTax / 100 × batch + prod_tax + mat_sell)
profit_tomorrow = sell × batch − (sell × (SellTax + BrokerFee) / 100 × batch + prod_tax + mat_sell)
```

- `buy` и `sell` в формулах — цены продукта.
- Налог «завтра» считается от `sell`, налог «сейчас» от `buy`.
- Все суммы округляются до 2 знаков.

## Признаки

| Поле | Условие |
|------|---------|
| `is_alpha` | `true`, если для каждого навыка чертежа `alpha_level > 0` и требуемый уровень не выше `alpha_level`. Чертёж без навыков тоже получает `true` |
| `is_inaccurate` | `true`, если у любого материала нет цены в `materials` или его `sell` равен 0: затраты тогда занижены, прибыль завышена |

## Результат

```json
{
  "name": "Bantam Blueprint",
  "id": 683,
  "buy": 135000,
  "sell": 135100,
  "mat_sell": 302343.75,
  "is_alpha": true,
  "is_inaccurate": false,
  "profit_now": -236236.09,
  "profit_tomorrow": -239521.09
}
```

| Поле | Описание |
|------|----------|
| `name` | Название чертежа, `Unknown Blueprint` если названия нет |
| `id` | `type_id` чертежа |
| `buy`, `sell` | Цены продукта по региону |
| `mat_sell` | Стоимость материалов по их sell |
| `profit_now`, `profit_tomorrow` | Прибыль за один прогон |

## Налоги

Файл `Data/STATIC/taxes.json` обязателен, без него бросается `FileNotFoundException`: с нулевыми налогами прибыль была бы неверной.

```json
{
  "production": { "System Cost Index": 17.9, "Facility Tax": 0.25, "Alpha Clone Penalty": 0.25, "SCC Surcharge": 4.0 },
  "sell": { "Sell Tax": 7.5, "Broker's Fee": 2.5 }
}
```

Блок `production` суммируется целиком, из блока `sell` читаются ключи `Sell Tax` и `Broker's Fee`.

## Время выполнения

**9,71 с**, 4 267 чертежей (замер до добавления кеша цен, включал загрузку ордеров региона). Теперь загрузки рынка в этой функции нет, время нужно замерить заново.

## Используемые данные

| Источник | Назначение |
|----------|------------|
| `Data/SDE/types.jsonl` | Названия и признак `published` |
| `Data/SDE/blueprints.jsonl` | Материалы, навыки, продукты |
| `Data/STATIC/taxes.json` | Налоги (вручную) |
| `Data/market.db` через `Load_market` | Цены продуктов (при отсутствии свежего снимка загружаются из ESI `markets/10000002/orders/`) |
