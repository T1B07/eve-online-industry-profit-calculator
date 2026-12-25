# Render_production_graph

Записывает HTML-страницу схемы с данными внутри.

## Сигнатура

```
string Render_production_graph(JsonObject graph)
```

Возвращает путь к файлу `Data/Debug/production_graph.html`.

Шаблон страницы лежит в константе `Graph_template` (одна строка C# raw string). Функция заменяет в нём маркер `__DATA__` на `graph.ToJsonString()`. Страница самодостаточна: SVG и JavaScript без внешних библиотек, работает офлайн.

Описание самой страницы: `Graph_viewer.md`.
