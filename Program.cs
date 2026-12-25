using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

internal class Program
{
    private const int Region_id = 10000002;
    private const int Bulk_parallel = 5;
    private const int Items_parallel = 25;
    private const int Names_parallel = 10;
    private const int Max_attempts = 5;
    private const int Original_runs = 5;
    private const string Other_origin = "Прочее";
    private const int Price_max_age_minutes = 60;
    private const string Esi_url = "https://esi.evetech.net/latest";
    private const string Sde_url = "https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip";

    private static readonly string Data_dir = Path.Combine(Directory.GetCurrentDirectory(), "Data");
    private static readonly string Sde_dir = Path.Combine(Data_dir, "SDE");
    private static readonly string Static_dir = Path.Combine(Data_dir, "STATIC");
    private static readonly string Debug_dir = Path.Combine(Data_dir, "Debug");
    private static readonly string Market_db_path = Path.Combine(Data_dir, "market.db");
    private static Dictionary<int, (double Buy, double Sell)>? Market_memo;
    private static long Market_taken_at;
    private static readonly JsonSerializerOptions Json_options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [STAThread]
    private static void Main(string[] args)
    {
        while (true)
        {
            Console.WriteLine("1 - контракты");
            Console.WriteLine("2 - список предметов");
            Console.WriteLine("3 - схема производства");
            var choice = Console.ReadLine()?.Trim();

            if (choice != "1" && choice != "2" && choice != "3")
            {
                Console.WriteLine("Неверный ввод");
                continue;
            }

            if (choice == "3")
            {
                Run_graph();
                return;
            }

            var blueprints = Prepare_blueprints();

            if (choice == "1")
            {
                Run_contracts(blueprints);
            }
            else
            {
                Run_items(blueprints);
            }

            return;
        }
    }

    private static JsonArray Prepare_blueprints()
    {
        var timer = Stopwatch.StartNew();
        var materials = Extract_materials();
        Console.WriteLine($"materials: {materials.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var skills = Extract_skills();
        Console.WriteLine($"skills: {skills.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var priced_materials = Get_prices(materials);
        Console.WriteLine($"prices: {priced_materials.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var blueprints = Get_blueprints(priced_materials, skills);
        Console.WriteLine($"blueprints: {blueprints.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        return blueprints;
    }

    private static void Run_contracts(JsonArray blueprints)
    {
        var timer = Stopwatch.StartNew();
        var contracts = Get_contracts();
        Console.WriteLine($"contracts: {contracts.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var filtered_contracts = Filter_by_blacklist(contracts);
        Console.WriteLine($"filtered contracts: {filtered_contracts.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var contract_items = Get_contract_items(filtered_contracts);
        Console.WriteLine($"contract items: {contract_items.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var bid_contracts = Get_auction_bids(filtered_contracts);
        Console.WriteLine($"contracts with bids: {bid_contracts.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var profit_contracts = Calc_contract_profit(bid_contracts, contract_items, blueprints);
        Console.WriteLine($"contracts with profit: {profit_contracts.Count}, {timer.Elapsed.TotalSeconds:F2} s");

        timer.Restart();
        var result = Filter_contracts(profit_contracts, contract_items, blueprints, true);
        Console.WriteLine($"profitable: auction now {result["auction_profit_now"]!.AsArray().Count}, "
            + $"auction tomorrow {result["auction_profit_tomorrow"]!.AsArray().Count}, "
            + $"exchange now {result["item_exchange_profit_now"]!.AsArray().Count}, "
            + $"exchange tomorrow {result["item_exchange_profit_tomorrow"]!.AsArray().Count}, "
            + $"{timer.Elapsed.TotalSeconds:F2} s");

        Write_contracts_view(result, contract_items, blueprints);
    }

    private static void Write_contracts_view(JsonObject lists, JsonObject contract_items, JsonArray blueprints)
    {
        var profits = new Dictionary<int, (double Now, double Tomorrow, bool Inaccurate)>();
        foreach (var blueprint in blueprints)
            profits[blueprint!["id"]!.GetValue<int>()] = (
                Read_number(blueprint["profit_now"]!),
                Read_number(blueprint["profit_tomorrow"]!),
                blueprint["is_inaccurate"]!.GetValue<bool>());

        var contract_ids = new HashSet<string>();
        foreach (var list in lists)
            foreach (var row in list.Value!.AsArray())
                contract_ids.Add(row!["contract_id"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture));

        var wanted = new HashSet<int>();
        foreach (var id in contract_ids)
        {
            var entry = contract_items[id];
            if (entry == null) continue;
            foreach (var item in entry["items"]!.AsArray()) wanted.Add(item!["type_id"]!.GetValue<int>());
        }
        var types = Read_types(Path.Combine(Sde_dir, "types.jsonl"), wanted);

        var items = new JsonObject();
        foreach (var id in contract_ids)
        {
            var entry = contract_items[id];
            if (entry == null) continue;
            var rows = new JsonArray();
            foreach (var item in entry["items"]!.AsArray())
            {
                var type_id = item!["type_id"]!.GetValue<int>();
                var is_included = item["is_included"]!.GetValue<bool>();
                var row = new JsonObject
                {
                    ["type_id"] = type_id,
                    ["name"] = types.TryGetValue(type_id, out var type) && type.Name.Length > 0 ? type.Name : $"Type {type_id}",
                    ["quantity"] = item["quantity"]!.GetValue<int>(),
                    ["runs"] = item["runs"]!.GetValue<int>(),
                    ["is_copy"] = item["is_blueprint_copy"]!.GetValue<bool>(),
                    ["is_included"] = is_included
                };
                if (is_included && profits.TryGetValue(type_id, out var profit))
                {
                    row["profit_now"] = Math.Round(profit.Now, 2);
                    row["profit_tomorrow"] = Math.Round(profit.Tomorrow, 2);
                    row["is_inaccurate"] = profit.Inaccurate;
                }
                rows.Add(row);
            }
            items[id] = rows;
        }

        var view = new JsonObject
        {
            ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["original_runs"] = Original_runs,
            ["lists"] = lists.DeepClone(),
            ["items"] = items
        };
        Write_debug("contracts_view.json", view);
        Console.WriteLine($"contracts view: {contract_ids.Count} contracts, file Data/Debug/contracts_view.json");
    }


    private static void Run_items(JsonArray blueprints)
    {
        string text;

        while (true)
        {
            Console.WriteLine("Скопируйте список предметов и нажмите Enter");
            Console.ReadLine();
            text = Read_clipboard();

            if (!string.IsNullOrWhiteSpace(text))
            {
                break;
            }

            Console.WriteLine("Буфер обмена пуст");
        }

        var timer = Stopwatch.StartNew();
        var result = Analyze_item_list(text, blueprints, true);
        Console.WriteLine($"items: {result["items"]!.AsArray().Count}, "
            + $"alpha: {result["alpha"]!.AsArray().Count}, "
            + $"unmatched: {result["unmatched"]!.AsArray().Count}, "
            + $"{timer.Elapsed.TotalSeconds:F2} s");
    }

    private static void Run_graph()
    {
        var timer = Stopwatch.StartNew();
        var graph = Build_production_graph(true);
        Console.WriteLine($"graph: items {graph["items"]!.AsArray().Count}, recipes {graph["recipes"]!.AsArray().Count}, {timer.Elapsed.TotalSeconds:F2} s");
        var raw_items = graph["items"]!.AsArray().Where(i => i!["origin"]!.GetValue<string>().Length > 0).ToList();
        Console.WriteLine($"raw items: {raw_items.Count}, in \"{Other_origin}\": {raw_items.Count(i => i!["origin"]!.GetValue<string>() == Other_origin)}");

        timer.Restart();
        var path = Render_production_graph(graph);
        Console.WriteLine($"html: {path}, {timer.Elapsed.TotalSeconds:F2} s");

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception)
        {
            Console.WriteLine("WARNING: could not open the file automatically, open it in a browser manually");
        }
    }

    private static string Read_clipboard()
    {
        return Clipboard.ContainsText() ? Clipboard.GetText() : string.Empty;
    }

    private static int Read_number(string text, string label)
    {
        var match = Regex.Match(text, label + @":\s*(\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    private static double Read_value(JsonNode? node)
    {
        return double.Parse(node!.ToJsonString(), CultureInfo.InvariantCulture);
    }

    private static double Sum_positive(IEnumerable<JsonObject> source, string field)
    {
        return Math.Round(source.Sum(x => Math.Max(0, x[field]!.GetValue<double>())), 2);
    }

    private static (JsonArray Parsed, JsonArray Unmatched) Parse_items(string text)
    {
        var parsed = new JsonArray();
        var unmatched = new JsonArray();
        var lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var parts = line.Split('\t');

            var short_numbered = parts.Length >= 2 && int.TryParse(parts[0].Trim(), out _);
            var short_name_source = short_numbered ? parts[1].Trim() : parts[0].Trim();

            if (parts.Length < 5 && short_name_source.Length > 0 && (short_numbered || short_name_source.EndsWith('*') || parts.Length < 3))
            {
                var short_name = short_name_source;
                var short_copy = short_name.EndsWith('*');
                var clean_name = short_name.TrimEnd('*').Trim();

                parsed.Add(new JsonObject
                {
                    ["line"] = i + 1,
                    ["name"] = clean_name,
                    ["quantity"] = 1,
                    ["is_original"] = !short_copy,
                    ["runs"] = short_copy ? 1 : Original_runs,
                    ["material_efficiency"] = 0,
                    ["time_efficiency"] = 0
                });
                continue;
            }

            if (parts.Length < 5)
            {
                unmatched.Add(new JsonObject { ["line"] = i + 1, ["text"] = line.Trim(), ["reason"] = "недостаточно колонок" });
                continue;
            }

            var name = parts[0].Trim().TrimEnd('*').Trim();
            var description = parts[4].Trim();

            if (!int.TryParse(new string(parts[1].Where(char.IsDigit).ToArray()), out var quantity) || quantity < 1)
            {
                unmatched.Add(new JsonObject { ["line"] = i + 1, ["text"] = name, ["reason"] = "некорректное количество" });
                continue;
            }

            var is_copy = description.StartsWith("КОПИЯ ЧЕРТЕЖЕЙ", StringComparison.OrdinalIgnoreCase);
            var is_original = description.StartsWith("ИСХОДНЫЕ ЧЕРТЕЖИ", StringComparison.OrdinalIgnoreCase);

            if (!is_copy && !is_original)
            {
                unmatched.Add(new JsonObject { ["line"] = i + 1, ["text"] = name, ["reason"] = "неизвестный тип чертежа" });
                continue;
            }

            var runs = is_original ? Original_runs : Math.Max(Read_number(description, "Прогонов"), 1);

            parsed.Add(new JsonObject
            {
                ["line"] = i + 1,
                ["name"] = name,
                ["quantity"] = quantity,
                ["is_original"] = is_original,
                ["runs"] = runs,
                ["material_efficiency"] = Read_number(description, "Экономия материалов"),
                ["time_efficiency"] = Read_number(description, "Экономия времени")
            });
        }

        return (parsed, unmatched);
    }

    private static JsonObject Analyze_item_list(string text, JsonArray blueprints, bool Is_debug = false)
    {
        var blueprint_map = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);

        foreach (var blueprint in blueprints)
        {
            var blueprint_name = blueprint!["name"]!.GetValue<string>();

            if (blueprint_name == "Unknown Blueprint")
            {
                continue;
            }

            blueprint_map.TryAdd(blueprint_name, blueprint);
        }

        var (parsed, unmatched) = Parse_items(text);
        var items = new List<JsonObject>();

        foreach (var entry in parsed)
        {
            var name = entry!["name"]!.GetValue<string>();
            var line = entry["line"]!.GetValue<int>();

            if (!blueprint_map.TryGetValue(name, out var found))
            {
                unmatched.Add(new JsonObject { ["line"] = line, ["text"] = name, ["reason"] = "чертёж не найден" });
                continue;
            }

            var quantity = entry["quantity"]!.GetValue<int>();
            var runs = entry["runs"]!.GetValue<int>();
            var now_per_run = Read_value(found["profit_now"]);
            var tomorrow_per_run = Read_value(found["profit_tomorrow"]);

            items.Add(new JsonObject
            {
                ["line"] = line,
                ["name"] = name,
                ["id"] = found["id"]!.DeepClone(),
                ["quantity"] = quantity,
                ["is_original"] = entry["is_original"]!.GetValue<bool>(),
                ["runs"] = runs,
                ["material_efficiency"] = entry["material_efficiency"]!.GetValue<int>(),
                ["time_efficiency"] = entry["time_efficiency"]!.GetValue<int>(),
                ["is_alpha"] = found["is_alpha"]!.GetValue<bool>(),
                ["is_inaccurate"] = found["is_inaccurate"]!.GetValue<bool>(),
                ["profit_now_per_run"] = now_per_run,
                ["profit_tomorrow_per_run"] = tomorrow_per_run,
                ["profit_now"] = Math.Round(now_per_run * runs * quantity, 2),
                ["profit_tomorrow"] = Math.Round(tomorrow_per_run * runs * quantity, 2)
            });
        }

        var alpha = items
            .Where(x => x["is_alpha"]!.GetValue<bool>())
            .OrderBy(x => x["is_inaccurate"]!.GetValue<bool>())
            .ThenByDescending(x => x["profit_now"]!.GetValue<double>())
            .ToList();

        var totals = new JsonObject
        {
            ["items_count"] = items.Count,
            ["alpha_count"] = alpha.Count,
            ["unmatched_count"] = unmatched.Count,
            ["inaccurate_count"] = items.Count(x => x["is_inaccurate"]!.GetValue<bool>()),
            ["alpha_profit_now"] = Sum_positive(alpha, "profit_now"),
            ["alpha_profit_tomorrow"] = Sum_positive(alpha, "profit_tomorrow"),
            ["all_profit_now"] = Sum_positive(items, "profit_now"),
            ["all_profit_tomorrow"] = Sum_positive(items, "profit_tomorrow")
        };

        var result = new JsonObject
        {
            ["items"] = new JsonArray(items.Select(x => x.DeepClone()).ToArray()),
            ["alpha"] = new JsonArray(alpha.Select(x => x.DeepClone()).ToArray()),
            ["unmatched"] = unmatched,
            ["totals"] = totals
        };

        if (Is_debug)
        {
            Directory.CreateDirectory("Data/Debug");
            File.WriteAllText("Data/Debug/items_analysis.json", result.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }

        return result;
    }


    private static JsonArray Extract_materials(bool Is_debug = false, bool Allow_download = true)
    {
        var rows = Extract_items(
            "materials",
            (id, name) => new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["buy"] = 0,
                ["sell"] = 0,
                ["adjusted"] = 0
            },
            Allow_download);
        if (Is_debug) Write_debug("materials.json", rows);
        return rows;
    }

    private static JsonArray Extract_skills(bool Is_debug = false, bool Allow_download = true)
    {
        var alpha_levels = Read_alpha_levels();
        var rows = Extract_items(
            "skills",
            (id, name) => new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["alpha_level"] = alpha_levels.GetValueOrDefault(id)
            },
            Allow_download);
        if (Is_debug) Write_debug("skills.json", rows);
        return rows;
    }

    private static Dictionary<int, int> Read_alpha_levels()
    {
        var result = new Dictionary<int, int>();
        var path = Path.Combine(Static_dir, "alpha_levels.json");
        if (!File.Exists(path))
        {
            Console.WriteLine($"WARNING: {path} not found, all alpha_level values set to 0");
            return result;
        }
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var element in document.RootElement.EnumerateArray())
            result[element.GetProperty("id").GetInt32()] = element.GetProperty("alpha_level").GetInt32();
        return result;
    }

    private static JsonArray Extract_items(string items_field, Func<int, string, JsonObject> make_row, bool allow_download)
    {
        Ensure_sde(new[] { "types.jsonl", "blueprints.jsonl" }, allow_download);

        var blueprints = Read_blueprints(Path.Combine(Sde_dir, "blueprints.jsonl"), items_field);
        var wanted = new HashSet<int>(blueprints.SelectMany(b => b.Products.Concat(b.Items)));
        var types = Read_types(Path.Combine(Sde_dir, "types.jsonl"), wanted);

        bool Is_published(int id) => types.TryGetValue(id, out var t) && t.Published;

        var ids = new SortedSet<int>();
        foreach (var blueprint in blueprints)
        {
            if (!blueprint.Products.Any(Is_published)) continue;
            foreach (var id in blueprint.Items)
                if (Is_published(id) && types[id].Name.Length > 0) ids.Add(id);
        }

        var rows = new JsonArray();
        foreach (var id in ids) rows.Add(make_row(id, types[id].Name));
        return rows;
    }

    private static void Ensure_sde(string[] files, bool allow_download)
    {
        Directory.CreateDirectory(Sde_dir);
        var missing = files.Where(f => !File.Exists(Path.Combine(Sde_dir, f))).ToArray();
        if (missing.Length == 0) return;

        if (!allow_download)
            throw new FileNotFoundException($"SDE files not found in {Sde_dir}: {string.Join(", ", missing)}");

        var zip_path = Path.Combine(Path.GetTempPath(), "eve-sde-latest-jsonl.zip");

        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("eve-contracts/1.0");
            using var request = new HttpRequestMessage(HttpMethod.Get, Sde_url);
            using var response = http.Send(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var network = response.Content.ReadAsStream();
            using var file = File.Create(zip_path);
            network.CopyTo(file);
        }

        using (var zip = ZipFile.OpenRead(zip_path))
        {
            foreach (var name in missing)
            {
                var entry = zip.Entries.FirstOrDefault(e => e.Name == name)
                    ?? throw new FileNotFoundException($"{name} not found in downloaded SDE archive");
                entry.ExtractToFile(Path.Combine(Sde_dir, name), true);
            }
        }

        File.Delete(zip_path);
    }

    private static List<(int[] Products, int[] Items)> Read_blueprints(string path, string items_field)
    {
        var result = new List<(int[] Products, int[] Items)>();
        For_each_line(path, root =>
        {
            if (!root.TryGetProperty("activities", out var activities)) return;
            if (!activities.TryGetProperty("manufacturing", out var manufacturing)) return;
            result.Add((Read_type_ids(manufacturing, "products"), Read_type_ids(manufacturing, items_field)));
        });
        return result;
    }

    private static Dictionary<int, (bool Published, string Name)> Read_types(string path, HashSet<int> wanted)
    {
        var result = new Dictionary<int, (bool Published, string Name)>();
        For_each_line(path, root =>
        {
            var id = root.GetProperty("_key").GetInt32();
            if (!wanted.Contains(id)) return;
            var published = root.TryGetProperty("published", out var p) && p.ValueKind == JsonValueKind.True;
            var name = root.TryGetProperty("name", out var n) && n.TryGetProperty("en", out var en)
                ? en.GetString() ?? ""
                : "";
            result[id] = (published, name);
        });
        return result;
    }

    private static int[] Read_type_ids(JsonElement parent, string field)
    {
        if (!parent.TryGetProperty(field, out var array) || array.ValueKind != JsonValueKind.Array)
            return Array.Empty<int>();
        var ids = new List<int>();
        foreach (var element in array.EnumerateArray())
            if (element.TryGetProperty("typeID", out var id)) ids.Add(id.GetInt32());
        return ids.ToArray();
    }

    private static void For_each_line(string path, Action<JsonElement> handle)
    {
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            using var document = JsonDocument.Parse(line);
            handle(document.RootElement);
        }
    }

    private static JsonArray Get_prices(JsonArray materials, bool Is_debug = false)
    {
        using var http = Create_esi_client();
        var adjusted = Read_adjusted_prices(http);
        var wanted = new HashSet<int>(materials.Select(m => m!["id"]!.GetValue<int>()));
        var prices = Read_region_prices(http, wanted);

        var result = new JsonArray();
        foreach (var source in materials)
        {
            var row = source!.DeepClone().AsObject();
            var id = row["id"]!.GetValue<int>();
            prices.TryGetValue(id, out var price);
            row["buy"] = price.Buy;
            row["sell"] = price.Sell;
            if (adjusted.TryGetValue(id, out var adjusted_price)) row["adjusted"] = adjusted_price;
            result.Add(row);
        }

        if (Is_debug) Write_debug("materials_prices.json", result);
        return result;
    }

    private static Dictionary<int, double> Read_adjusted_prices(HttpClient http)
    {
        var result = new Dictionary<int, double>();
        var (body, _) = Fetch_page(http, $"{Esi_url}/markets/prices/");
        if (body.Length == 0)
        {
            Console.WriteLine("WARNING: adjusted prices request failed, adjusted values left unchanged");
            return result;
        }
        using var document = JsonDocument.Parse(body);
        foreach (var item in document.RootElement.EnumerateArray())
            if (item.TryGetProperty("type_id", out var id) && item.TryGetProperty("adjusted_price", out var price))
                result[id.GetInt32()] = price.GetDouble();
        return result;
    }

    private static (string Body, int Pages) Fetch_page(HttpClient http, string url)
    {
        for (var attempt = 1; attempt <= Max_attempts; attempt++)
        {
            var wait_ms = 500 * attempt;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = http.Send(request);
                if (response.IsSuccessStatusCode)
                {
                    var pages = response.Headers.TryGetValues("X-Pages", out var values) && int.TryParse(values.First(), out var p) ? p : 1;
                    using var reader = new StreamReader(response.Content.ReadAsStream());
                    return (reader.ReadToEnd(), pages);
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retry_after = response.Headers.RetryAfter?.Delta;
                    wait_ms = retry_after.HasValue
                        ? (int)retry_after.Value.TotalMilliseconds
                        : 5000 * (1 << (attempt - 1));
                }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            Thread.Sleep(wait_ms);
        }
        return ("", 1);
    }

    private static HttpClient Create_esi_client()
    {
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 30,
            AutomaticDecompression = DecompressionMethods.All
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("eve-contracts/1.0");
        return http;
    }

    private static JsonArray Get_blueprints(JsonArray materials, JsonArray skills, bool Is_debug = false, bool Allow_download = true)
    {
        Ensure_sde(new[] { "types.jsonl", "blueprints.jsonl" }, Allow_download);

        var taxes = Read_taxes();
        var material_prices = new Dictionary<int, (double Buy, double Sell, double Adjusted)>();
        foreach (var node in materials)
            material_prices[(int)Read_number(node["id"])] =
                (Read_number(node["buy"]), Read_number(node["sell"]), Read_number(node["adjusted"]));

        var alpha_levels = new Dictionary<int, int>();
        foreach (var node in skills)
            alpha_levels[(int)Read_number(node["id"])] = (int)Read_number(node["alpha_level"]);

        var manufacturing = Read_manufacturing(Path.Combine(Sde_dir, "blueprints.jsonl"));
        var wanted_types = new HashSet<int>();
        foreach (var item in manufacturing)
        {
            wanted_types.Add(item.Id);
            wanted_types.Add(item.Product);
        }
        var types = Read_types(Path.Combine(Sde_dir, "types.jsonl"), wanted_types);

        var published = manufacturing
            .Where(m => types.TryGetValue(m.Product, out var t) && t.Published)
            .ToList();
        using var http = Create_esi_client();
        var region_prices = Read_region_prices(http, new HashSet<int>(published.Select(m => m.Product)));

        var rows = new JsonArray();
        foreach (var item in published)
        {
            var mat_sell = 0.0;
            var adjusted_cost = 0.0;
            var is_inaccurate = false;
            foreach (var (material_id, quantity) in item.Materials)
            {
                var found = material_prices.TryGetValue(material_id, out var price);
                if (!found || price.Sell <= 0) is_inaccurate = true;
                mat_sell += quantity * price.Sell;
                adjusted_cost += quantity * price.Adjusted;
            }

            region_prices.TryGetValue(item.Product, out var product_price);
            var prod_tax = adjusted_cost * taxes.Production / 100;
            var profit_now = product_price.Buy * item.Batch
                - (product_price.Buy * taxes.Sell / 100 * item.Batch + prod_tax + mat_sell);
            var profit_tomorrow = product_price.Sell * item.Batch
                - (product_price.Sell * (taxes.Sell + taxes.Broker) / 100 * item.Batch + prod_tax + mat_sell);

            var is_alpha = item.Skills.All(s =>
                alpha_levels.TryGetValue(s.Id, out var level) && level > 0 && s.Level <= level);

            var name = types.TryGetValue(item.Id, out var type) && type.Name.Length > 0 ? type.Name : "Unknown Blueprint";

            rows.Add(new JsonObject
            {
                ["name"] = name,
                ["id"] = item.Id,
                ["buy"] = Math.Round(product_price.Buy, 2),
                ["sell"] = Math.Round(product_price.Sell, 2),
                ["mat_sell"] = Math.Round(mat_sell, 2),
                ["is_alpha"] = is_alpha,
                ["is_inaccurate"] = is_inaccurate,
                ["profit_now"] = Math.Round(profit_now, 2),
                ["profit_tomorrow"] = Math.Round(profit_tomorrow, 2)
            });
        }

        if (Is_debug) Write_debug("blueprints.json", rows);
        return rows;
    }

    private static (double Production, double Sell, double Broker) Read_taxes()
    {
        var path = Path.Combine(Static_dir, "taxes.json");
        if (!File.Exists(path)) throw new FileNotFoundException($"Taxes file not found: {path}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var production = 0.0;
        foreach (var tax in root.GetProperty("production").EnumerateObject()) production += tax.Value.GetDouble();
        var sell = root.GetProperty("sell");
        return (production, sell.GetProperty("Sell Tax").GetDouble(), sell.GetProperty("Broker's Fee").GetDouble());
    }

    private static List<(int Id, int Product, int Batch, (int Id, int Quantity)[] Materials, (int Id, int Level)[] Skills)> Read_manufacturing(string path)
    {
        var result = new List<(int Id, int Product, int Batch, (int Id, int Quantity)[] Materials, (int Id, int Level)[] Skills)>();
        For_each_line(path, root =>
        {
            if (!root.TryGetProperty("activities", out var activities)) return;
            if (!activities.TryGetProperty("manufacturing", out var manufacturing)) return;
            if (!manufacturing.TryGetProperty("products", out var products) || products.GetArrayLength() == 0) return;
            var first = products[0];
            if (!first.TryGetProperty("typeID", out var product_id)) return;
            var batch = first.TryGetProperty("quantity", out var quantity) ? quantity.GetInt32() : 1;
            result.Add((
                root.GetProperty("_key").GetInt32(),
                product_id.GetInt32(),
                batch,
                Read_pairs(manufacturing, "materials", "quantity"),
                Read_pairs(manufacturing, "skills", "level")));
        });
        return result;
    }

    private static (int Id, int Value)[] Read_pairs(JsonElement parent, string field, string value_field)
    {
        if (!parent.TryGetProperty(field, out var array) || array.ValueKind != JsonValueKind.Array)
            return Array.Empty<(int, int)>();
        var pairs = new List<(int Id, int Value)>();
        foreach (var element in array.EnumerateArray())
            if (element.TryGetProperty("typeID", out var id))
                pairs.Add((id.GetInt32(), element.TryGetProperty(value_field, out var value) ? value.GetInt32() : 0));
        return pairs.ToArray();
    }

    private static Dictionary<int, (double Buy, double Sell)> Read_region_prices(HttpClient http, HashSet<int> wanted)
    {
        var market = Load_market(http);
        var prices = new Dictionary<int, (double Buy, double Sell)>();
        foreach (var id in wanted)
            if (market.TryGetValue(id, out var price)) prices[id] = price;
        return prices;
    }

    private static Dictionary<int, (double Buy, double Sell)> Load_market(HttpClient http)
    {
        if (Market_memo != null) return Market_memo;

        Directory.CreateDirectory(Data_dir);
        using var db = new SqliteConnection($"Data Source={Market_db_path}");
        db.Open();
        using (var create = db.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS snapshots (id INTEGER PRIMARY KEY AUTOINCREMENT, taken_at INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS prices (snapshot_id INTEGER NOT NULL, type_id INTEGER NOT NULL, buy REAL NOT NULL, sell REAL NOT NULL, PRIMARY KEY (snapshot_id, type_id)) WITHOUT ROWID;
                """;
            create.ExecuteNonQuery();
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (last_id, last_taken) = Read_last_snapshot(db);
        if (last_id > 0 && now - last_taken < Price_max_age_minutes * 60L)
        {
            Console.WriteLine($"  prices from cache, age {(now - last_taken) / 60} min");
            Market_memo = Read_snapshot(db, last_id);
            Market_taken_at = last_taken;
            return Market_memo;
        }

        var (downloaded, complete) = Download_market(http);
        if (complete)
        {
            Save_snapshot(db, now, downloaded);
            Market_memo = downloaded;
            Market_taken_at = now;
        }
        else if (last_id > 0)
        {
            Console.WriteLine($"WARNING: market download incomplete, using cached prices, age {(now - last_taken) / 60} min");
            Market_memo = Read_snapshot(db, last_id);
            Market_taken_at = last_taken;
        }
        else
        {
            Console.WriteLine("WARNING: market download incomplete and no cache, prices may be incomplete");
            Market_memo = downloaded;
            Market_taken_at = now;
        }
        return Market_memo;
    }

    private static (long Id, long Taken) Read_last_snapshot(SqliteConnection db)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, taken_at FROM snapshots ORDER BY id DESC LIMIT 1";
        using var reader = command.ExecuteReader();
        return reader.Read() ? (reader.GetInt64(0), reader.GetInt64(1)) : (0, 0);
    }

    private static Dictionary<int, (double Buy, double Sell)> Read_snapshot(SqliteConnection db, long snapshot_id)
    {
        var prices = new Dictionary<int, (double Buy, double Sell)>();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT type_id, buy, sell FROM prices WHERE snapshot_id = $id";
        command.Parameters.AddWithValue("$id", snapshot_id);
        using var reader = command.ExecuteReader();
        while (reader.Read()) prices[reader.GetInt32(0)] = (reader.GetDouble(1), reader.GetDouble(2));
        return prices;
    }

    private static void Save_snapshot(SqliteConnection db, long taken_at, Dictionary<int, (double Buy, double Sell)> prices)
    {
        using var transaction = db.BeginTransaction();
        long snapshot_id;
        using (var insert = db.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO snapshots (taken_at) VALUES ($taken); SELECT last_insert_rowid()";
            insert.Parameters.AddWithValue("$taken", taken_at);
            snapshot_id = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using var row = db.CreateCommand();
        row.Transaction = transaction;
        row.CommandText = "INSERT INTO prices (snapshot_id, type_id, buy, sell) VALUES ($snapshot, $type, $buy, $sell)";
        var snapshot_parameter = row.Parameters.Add("$snapshot", SqliteType.Integer);
        var type_parameter = row.Parameters.Add("$type", SqliteType.Integer);
        var buy_parameter = row.Parameters.Add("$buy", SqliteType.Real);
        var sell_parameter = row.Parameters.Add("$sell", SqliteType.Real);
        snapshot_parameter.Value = snapshot_id;
        foreach (var entry in prices)
        {
            type_parameter.Value = entry.Key;
            buy_parameter.Value = entry.Value.Buy;
            sell_parameter.Value = entry.Value.Sell;
            row.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static (Dictionary<int, (double Buy, double Sell)> Prices, bool Complete) Download_market(HttpClient http)
    {
        var prices = new Dictionary<int, (double Buy, double Sell)>();
        var (first, pages) = Fetch_page(http, $"{Esi_url}/markets/{Region_id}/orders/?order_type=all&page=1");
        if (first.Length == 0)
        {
            Console.WriteLine("WARNING: region orders request failed, market prices are missing");
            return (prices, false);
        }
        Merge_orders_page(first, prices);

        var failed = 0;
        Parallel.For(2, pages + 1, new ParallelOptions { MaxDegreeOfParallelism = Bulk_parallel }, page =>
        {
            var (body, _) = Fetch_page(http, $"{Esi_url}/markets/{Region_id}/orders/?order_type=all&page={page}");
            if (body.Length == 0)
            {
                Console.WriteLine($"WARNING: region orders page {page} failed, market prices may be incomplete");
                Interlocked.Increment(ref failed);
                return;
            }
            Merge_orders_page(body, prices);
        });
        return (prices, failed == 0);
    }

    private static void Merge_orders_page(string body, Dictionary<int, (double Buy, double Sell)> prices)
    {
        var local = new Dictionary<int, (double Buy, double Sell)>();
        using (var document = JsonDocument.Parse(body))
        {
            foreach (var order in document.RootElement.EnumerateArray())
            {
                var type_id = order.GetProperty("type_id").GetInt32();
                var price = order.GetProperty("price").GetDouble();
                if (price <= 0) continue;
                local.TryGetValue(type_id, out var best);
                if (order.GetProperty("is_buy_order").GetBoolean())
                {
                    if (price > best.Buy) best.Buy = price;
                }
                else if (best.Sell == 0 || price < best.Sell)
                {
                    best.Sell = price;
                }
                local[type_id] = best;
            }
        }

        lock (prices)
        {
            foreach (var entry in local)
            {
                prices.TryGetValue(entry.Key, out var best);
                if (entry.Value.Buy > best.Buy) best.Buy = entry.Value.Buy;
                if (entry.Value.Sell > 0 && (best.Sell == 0 || entry.Value.Sell < best.Sell)) best.Sell = entry.Value.Sell;
                prices[entry.Key] = best;
            }
        }
    }

    private static double Read_number(JsonNode node)
    {
        return double.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static JsonArray Get_contracts(bool Is_debug = false)
    {
        using var http = Create_esi_client();
        var contracts = new JsonArray();
        var seen = new HashSet<long>();

        var (first, pages) = Fetch_page(http, $"{Esi_url}/contracts/public/{Region_id}/?page=1");
        if (first.Length == 0)
        {
            Console.WriteLine("WARNING: contracts request failed, contract list is empty");
            return contracts;
        }
        Merge_contracts_page(first, contracts, seen);

        Parallel.For(2, pages + 1, new ParallelOptions { MaxDegreeOfParallelism = Bulk_parallel }, page =>
        {
            var (body, _) = Fetch_page(http, $"{Esi_url}/contracts/public/{Region_id}/?page={page}");
            if (body.Length == 0)
            {
                Console.WriteLine($"WARNING: contracts page {page} failed, contract list may be incomplete");
                return;
            }
            Merge_contracts_page(body, contracts, seen);
        });

        if (Is_debug) Write_debug("contracts.json", contracts);
        return contracts;
    }

    private static void Merge_contracts_page(string body, JsonArray contracts, HashSet<long> seen)
    {
        var page = JsonNode.Parse(body)!.AsArray();
        lock (contracts)
        {
            foreach (var item in page)
            {
                if (!seen.Add(item!["contract_id"]!.GetValue<long>())) continue;
                contracts.Add(item.DeepClone());
            }
        }
    }

    private static JsonArray Filter_by_blacklist(JsonArray contracts, bool Is_debug = false)
    {
        var path = Path.Combine(Static_dir, "blacklist.json");
        var blacklist = new HashSet<long>();
        if (File.Exists(path))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var element in document.RootElement.EnumerateArray()) blacklist.Add(element.GetInt64());
        }
        else
        {
            Console.WriteLine($"WARNING: {path} not found, contracts are not filtered");
        }

        var result = new JsonArray();
        var removed = new HashSet<long>();
        foreach (var contract in contracts)
        {
            var contract_id = contract!["contract_id"]!.GetValue<long>();
            if (blacklist.Contains(contract_id))
            {
                removed.Add(contract_id);
                continue;
            }
            result.Add(contract.DeepClone());
        }

        var not_found = blacklist.Count(blacklisted => !removed.Contains(blacklisted));
        Console.WriteLine($"  blacklist: removed {removed.Count}, not found in contracts {not_found}");

        if (Is_debug) Write_debug("contracts_filtered.json", result);
        return result;
    }

    private static JsonObject Get_contract_items(JsonArray contracts, bool Is_debug = false)
    {
        var ids = new List<long>();
        foreach (var contract in contracts)
        {
            var type = contract!["type"]!.GetValue<string>();
            if (type == "auction" || type == "item_exchange") ids.Add(contract["contract_id"]!.GetValue<long>());
        }

        using var http = Create_esi_client();
        var result = new JsonObject();
        var done = 0;
        var failed = 0;

        Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = Items_parallel }, contract_id =>
        {
            var (ok, items) = Read_contract_items(http, contract_id);
            if (ok)
            {
                lock (result)
                    result[contract_id.ToString(CultureInfo.InvariantCulture)] = new JsonObject { ["items"] = items };
            }
            else
            {
                Interlocked.Increment(ref failed);
            }

            var count = Interlocked.Increment(ref done);
            if (count % 5000 == 0 || count == ids.Count)
                Console.WriteLine($"  {count}/{ids.Count}");
        });

        if (failed > 0)
            Console.WriteLine($"WARNING: items request failed for {failed} contracts, they are excluded from the result");

        if (Is_debug) Write_debug("contracts_items.json", result);
        return result;
    }

    private static (bool Ok, JsonArray Items) Read_contract_items(HttpClient http, long contract_id)
    {
        var items = new JsonArray();
        var page = 1;
        var pages = 1;
        while (page <= pages)
        {
            var (ok, body, total) = Fetch_contract_page(http, $"{Esi_url}/contracts/public/items/{contract_id}/?page={page}");
            if (!ok) return (false, items);
            pages = total;
            if (body.Length > 0)
            {
                using var document = JsonDocument.Parse(body);
                foreach (var element in document.RootElement.EnumerateArray())
                    items.Add(new JsonObject
                    {
                        ["type_id"] = element.GetProperty("type_id").GetInt32(),
                        ["quantity"] = Read_int(element, "quantity", 1),
                        ["is_blueprint_copy"] = Read_bool(element, "is_blueprint_copy", false),
                        ["runs"] = Read_int(element, "runs", 0),
                        ["is_included"] = Read_bool(element, "is_included", true)
                    });
            }
            page++;
        }
        return (true, items);
    }

    private static (bool Ok, string Body, int Pages) Fetch_contract_page(HttpClient http, string url)
    {
        for (var attempt = 1; attempt <= Max_attempts; attempt++)
        {
            var wait_ms = 1000 * attempt;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = http.Send(request);
                if (response.StatusCode == HttpStatusCode.NoContent || response.StatusCode == HttpStatusCode.NotFound)
                    return (true, "", 1);
                if (response.IsSuccessStatusCode)
                {
                    var pages = response.Headers.TryGetValues("X-Pages", out var values) && int.TryParse(values.First(), out var p) ? p : 1;
                    using var reader = new StreamReader(response.Content.ReadAsStream());
                    return (true, reader.ReadToEnd(), pages);
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retry_after = response.Headers.RetryAfter?.Delta;
                    wait_ms = retry_after.HasValue ? (int)retry_after.Value.TotalMilliseconds : 5000;
                }
                else if ((int)response.StatusCode == 420)
                {
                    wait_ms = 10000;
                }
                else if ((int)response.StatusCode < 500)
                {
                    return (false, "", 1);
                }
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }
            Thread.Sleep(wait_ms);
        }
        return (false, "", 1);
    }

    private static int Read_int(JsonElement element, string name, int fallback)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : fallback;
    }

    private static bool Read_bool(JsonElement element, string name, bool fallback)
    {
        return element.TryGetProperty(name, out var value)
            && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean()
            : fallback;
    }

    private static JsonArray Get_auction_bids(JsonArray contracts, bool Is_debug = false)
    {
        var result = new JsonArray();
        foreach (var contract in contracts) result.Add(contract!.DeepClone());

        var auctions = result
            .Where(c => c!["type"]!.GetValue<string>() == "auction")
            .Select(c => c!.AsObject())
            .ToList();

        using var http = Create_esi_client();
        var failed = 0;

        Parallel.ForEach(auctions, new ParallelOptions { MaxDegreeOfParallelism = Items_parallel }, auction =>
        {
            var contract_id = auction["contract_id"]!.GetValue<long>();
            var start_price = Read_number(auction["price"]!);
            auction["start_price"] = start_price;

            var (ok, highest) = Read_highest_bid(http, contract_id);
            if (!ok)
            {
                auction["is_inaccurate"] = true;
                Interlocked.Increment(ref failed);
                return;
            }
            auction["price"] = Math.Max(start_price, highest);
        });

        if (failed > 0)
            Console.WriteLine($"WARNING: bids request failed for {failed} auctions, they are marked inaccurate");

        if (Is_debug) Write_debug("contracts_bids.json", result);
        return result;
    }

    private static (bool Ok, double Highest) Read_highest_bid(HttpClient http, long contract_id)
    {
        double highest = 0;
        var page = 1;
        var pages = 1;
        while (page <= pages)
        {
            var (ok, body, total) = Fetch_contract_page(http, $"{Esi_url}/contracts/public/bids/{contract_id}/?page={page}");
            if (!ok) return (false, 0);
            pages = total;
            if (body.Length > 0)
            {
                using var document = JsonDocument.Parse(body);
                foreach (var bid in document.RootElement.EnumerateArray())
                {
                    var amount = bid.GetProperty("amount").GetDouble();
                    if (amount > highest) highest = amount;
                }
            }
            page++;
        }
        return (true, highest);
    }

    private static JsonArray Calc_contract_profit(JsonArray contracts, JsonObject contract_items, JsonArray blueprints, bool Is_debug = false)
    {

        var blueprint_profits = new Dictionary<int, (double Now, double Tomorrow, bool Inaccurate)>();
        foreach (var blueprint in blueprints)
            blueprint_profits[blueprint!["id"]!.GetValue<int>()] = (
                Read_number(blueprint["profit_now"]!),
                Read_number(blueprint["profit_tomorrow"]!),
                blueprint["is_inaccurate"]!.GetValue<bool>());

        var requested_types = new HashSet<int>();
        foreach (var entry in contract_items)
            foreach (var item in entry.Value!["items"]!.AsArray())
                if (!item!["is_included"]!.GetValue<bool>() && !item["is_blueprint_copy"]!.GetValue<bool>())
                    requested_types.Add(item["type_id"]!.GetValue<int>());

        var requested_prices = new Dictionary<int, (double Buy, double Sell)>();
        if (requested_types.Count > 0)
        {
            using var http = Create_esi_client();
            requested_prices = Read_region_prices(http, requested_types);
        }

        var result = new JsonArray();
        foreach (var source in contracts)
        {
            var contract = source!.DeepClone().AsObject();
            var profit_now = 0.0;
            var profit_tomorrow = 0.0;
            var requested_cost = 0.0;
            var is_inaccurate = contract["is_inaccurate"]?.GetValue<bool>() ?? false;

            var entry = contract_items[contract["contract_id"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture)];
            if (entry != null)
            {
                foreach (var item in entry["items"]!.AsArray())
                {
                    var type_id = item!["type_id"]!.GetValue<int>();
                    var quantity = item["quantity"]!.GetValue<int>();
                    var is_copy = item["is_blueprint_copy"]!.GetValue<bool>();

                    if (!item["is_included"]!.GetValue<bool>())
                    {
                        if (!is_copy && requested_prices.TryGetValue(type_id, out var requested) && requested.Sell > 0)
                            requested_cost += quantity * requested.Sell;
                        else
                            is_inaccurate = true;
                        continue;
                    }

                    if (!blueprint_profits.TryGetValue(type_id, out var profit)) continue;
                    var runs = is_copy ? Math.Max(item["runs"]!.GetValue<int>(), 1) : Original_runs;
                    var multiplier = (double)quantity * runs;
                    var counted = false;
                    if (profit.Now > 0)
                    {
                        profit_now += profit.Now * multiplier;
                        counted = true;
                    }
                    if (profit.Tomorrow > 0)
                    {
                        profit_tomorrow += profit.Tomorrow * multiplier;
                        counted = true;
                    }
                    if (counted && profit.Inaccurate) is_inaccurate = true;
                }
            }

            contract["profit_now"] = Math.Round(profit_now, 2);
            contract["profit_tomorrow"] = Math.Round(profit_tomorrow, 2);
            contract["requested_cost"] = Math.Round(requested_cost, 2);
            contract["is_inaccurate"] = is_inaccurate;
            result.Add(contract);
        }

        if (Is_debug) Write_debug("contracts_profit.json", result);
        return result;
    }

    private static JsonObject Filter_contracts(JsonArray contracts, JsonObject contract_items, JsonArray blueprints, bool Is_debug = false)
    {
        var blueprint_info = new Dictionary<int, (string Name, double Now, double Tomorrow)>();
        foreach (var blueprint in blueprints)
            blueprint_info[blueprint!["id"]!.GetValue<int>()] = (
                blueprint["name"]!.GetValue<string>(),
                Read_number(blueprint["profit_now"]!),
                Read_number(blueprint["profit_tomorrow"]!));

        var candidates = new List<(JsonObject Contract, double Net_now, double Net_tomorrow)>();
        foreach (var node in contracts)
        {
            var contract = node!.AsObject();
            var type = contract["type"]!.GetValue<string>();
            if (type != "auction" && type != "item_exchange") continue;

            var price = Read_number(contract["price"]!);
            if (price <= 0) continue;

            var requested_cost = Read_number(contract["requested_cost"]!);
            var net_now = Read_number(contract["profit_now"]!) - price - requested_cost;
            var net_tomorrow = Read_number(contract["profit_tomorrow"]!) - price - requested_cost;
            if (net_now > 0 || net_tomorrow > 0) candidates.Add((contract, net_now, net_tomorrow));
        }

        var issuer_names = Read_issuer_names(
            candidates.Select(c => c.Contract["issuer_id"]!.GetValue<long>()).Distinct().ToList());

        JsonArray Build_list(string type, bool is_now)
        {
            double Net((JsonObject Contract, double Net_now, double Net_tomorrow) c) => is_now ? c.Net_now : c.Net_tomorrow;

            var selected = candidates
                .Where(c => c.Contract["type"]!.GetValue<string>() == type && Net(c) > 0)
                .OrderBy(c => c.Contract["is_inaccurate"]?.GetValue<bool>() ?? false)
                .ThenByDescending(Net);

            var list = new JsonArray();
            foreach (var candidate in selected)
            {
                var contract = candidate.Contract;
                var issuer_id = contract["issuer_id"]!.GetValue<long>();
                var row = new JsonObject
                {
                    ["contract_id"] = contract["contract_id"]!.GetValue<long>(),
                    ["type"] = type,
                    ["issuer_id"] = issuer_id,
                    ["issuer_name"] = issuer_names.GetValueOrDefault(issuer_id, ""),
                    ["price"] = Read_number(contract["price"]!),
                    ["requested_cost"] = Read_number(contract["requested_cost"]!),
                    ["profit_now"] = Read_number(contract["profit_now"]!),
                    ["profit_tomorrow"] = Read_number(contract["profit_tomorrow"]!),
                    ["net_now"] = Math.Round(candidate.Net_now, 2),
                    ["net_tomorrow"] = Math.Round(candidate.Net_tomorrow, 2),
                    ["date_issued"] = contract["date_issued"]!.GetValue<string>(),
                    ["first_item"] = Find_first_item(contract, contract_items, blueprint_info),
                    ["is_inaccurate"] = contract["is_inaccurate"]?.GetValue<bool>() ?? false
                };
                if (contract["start_price"] != null) row["start_price"] = Read_number(contract["start_price"]!);
                list.Add(row);
            }
            return list;
        }

        var result = new JsonObject
        {
            ["auction_profit_now"] = Build_list("auction", true),
            ["auction_profit_tomorrow"] = Build_list("auction", false),
            ["item_exchange_profit_now"] = Build_list("item_exchange", true),
            ["item_exchange_profit_tomorrow"] = Build_list("item_exchange", false)
        };

        if (Is_debug)
            foreach (var entry in result)
                Write_debug($"{entry.Key}.json", entry.Value!);
        return result;
    }

    private static string Find_first_item(JsonObject contract, JsonObject contract_items, Dictionary<int, (string Name, double Now, double Tomorrow)> blueprint_info)
    {
        var entry = contract_items[contract["contract_id"]!.GetValue<long>().ToString(CultureInfo.InvariantCulture)];
        if (entry == null) return "";

        var best_name = "";
        var best_profit = double.MinValue;
        foreach (var item in entry["items"]!.AsArray())
        {
            if (!item!["is_included"]!.GetValue<bool>()) continue;
            if (!blueprint_info.TryGetValue(item["type_id"]!.GetValue<int>(), out var info)) continue;
            var profit = Math.Max(info.Now, info.Tomorrow);
            if (profit <= best_profit) continue;
            best_profit = profit;
            best_name = info.Name;
        }
        return best_name;
    }

    private static Dictionary<long, string> Read_issuer_names(List<long> issuer_ids)
    {
        var names = new Dictionary<long, string>();
        if (issuer_ids.Count == 0) return names;

        using var http = Create_esi_client();
        var failed = 0;

        Parallel.ForEach(issuer_ids, new ParallelOptions { MaxDegreeOfParallelism = Names_parallel }, issuer_id =>
        {
            var (ok, body, _) = Fetch_contract_page(http, $"{Esi_url}/characters/{issuer_id}/");
            if (!ok)
            {
                Interlocked.Increment(ref failed);
                return;
            }
            if (body.Length == 0) return;

            using var document = JsonDocument.Parse(body);
            var name = document.RootElement.TryGetProperty("name", out var value) ? value.GetString() ?? "" : "";
            lock (names) names[issuer_id] = name;
        });

        if (failed > 0)
            Console.WriteLine($"WARNING: name request failed for {failed} issuers, their issuer_name is empty");
        return names;
    }

    private static JsonObject Build_production_graph(bool Is_debug = false, bool Allow_download = true)
    {
        Ensure_sde(new[] { "types.jsonl", "blueprints.jsonl" }, Allow_download);

        var group_names = new Dictionary<int, (string Name, int Category)>();
        var category_names = new Dictionary<int, string>();
        try
        {
            Ensure_sde(new[] { "groups.jsonl", "categories.jsonl" }, Allow_download);
            group_names = Read_groups(Path.Combine(Sde_dir, "groups.jsonl"));
            category_names = Read_names(Path.Combine(Sde_dir, "categories.jsonl"));
        }
        catch (Exception ex) when (ex is FileNotFoundException || ex is HttpRequestException)
        {
            Console.WriteLine("WARNING: groups.jsonl or categories.jsonl unavailable, item groups left empty");
        }

        var manufacturing = Read_manufacturing(Path.Combine(Sde_dir, "blueprints.jsonl"));
        var wanted = new HashSet<int>();
        foreach (var entry in manufacturing)
        {
            wanted.Add(entry.Id);
            wanted.Add(entry.Product);
            foreach (var material in entry.Materials) wanted.Add(material.Id);
        }
        var types = Read_types(Path.Combine(Sde_dir, "types.jsonl"), wanted);
        var type_groups = Read_type_groups(Path.Combine(Sde_dir, "types.jsonl"), wanted);

        bool Is_published(int id) => types.TryGetValue(id, out var type) && type.Published && type.Name.Length > 0;

        var recipes = manufacturing
            .Where(m => Is_published(m.Product))
            .OrderBy(m => m.Product)
            .ThenBy(m => m.Id)
            .ToList();

        var first_inputs = new Dictionary<int, int[]>();
        var item_ids = new SortedSet<int>();
        foreach (var recipe in recipes)
        {
            var inputs = recipe.Materials.Where(m => Is_published(m.Id)).Select(m => m.Id).ToArray();
            first_inputs.TryAdd(recipe.Product, inputs);
            item_ids.Add(recipe.Product);
            foreach (var id in inputs) item_ids.Add(id);
        }
        var tiers = Calc_tiers(first_inputs);
        var origins = Read_origins();
        var alpha_levels = Read_alpha_levels();
        using var http = Create_esi_client();
        var market = Load_market(http);
        var adjusted_prices = Read_adjusted_prices(http);
        var production_rate = 0.0;
        var sell_rate = 0.0;
        try
        {
            var taxes = Read_taxes();
            production_rate = adjusted_prices.Count > 0 ? taxes.Production : 0;
            sell_rate = taxes.Sell;
        }
        catch (FileNotFoundException)
        {
            Console.WriteLine("WARNING: taxes.json not found, taxes are not included");
        }
        var raw_groups = new Dictionary<(string Group, string Category, string Origin), List<string>>();

        var items = new JsonArray();
        foreach (var id in item_ids)
        {
            var has_group = type_groups.TryGetValue(id, out var group_id) && group_names.ContainsKey(group_id);
            var group = has_group ? group_names[group_id] : (Name: "", Category: 0);
            var category = category_names.TryGetValue(group.Category, out var category_name) ? category_name : "";
            var origin = "";
            if (!first_inputs.ContainsKey(id))
            {
                origin = origins.TryGetValue(group.Name, out var by_group) ? by_group
                    : origins.TryGetValue(category, out var by_category) ? by_category
                    : Other_origin;
                var key = (group.Name, category, origin);
                if (!raw_groups.TryGetValue(key, out var names)) raw_groups[key] = names = new List<string>();
                names.Add(types[id].Name);
            }
            items.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = types[id].Name,
                ["group"] = group.Name,
                ["category"] = category,
                ["tier"] = tiers.TryGetValue(id, out var tier) ? tier : 0,
                ["origin"] = origin,
                ["buy"] = market.TryGetValue(id, out var price) ? Math.Round(price.Buy, 2) : 0,
                ["sell"] = price.Sell > 0 ? Math.Round(price.Sell, 2) : 0,
                ["adjusted"] = adjusted_prices.TryGetValue(id, out var adjusted_price) ? adjusted_price : 0
            });
        }

        var origin_list = new JsonArray();
        foreach (var origin in raw_groups.Keys.Select(k => k.Origin).Distinct()
            .OrderBy(o => o == Other_origin).ThenBy(o => o, StringComparer.CurrentCultureIgnoreCase))
            origin_list.Add(JsonValue.Create(origin));

        var recipe_rows = new JsonArray();
        foreach (var recipe in recipes)
        {
            var materials = new JsonArray();
            foreach (var material in recipe.Materials)
                if (Is_published(material.Id))
                    materials.Add(new JsonObject { ["id"] = material.Id, ["quantity"] = material.Quantity });
            recipe_rows.Add(new JsonObject
            {
                ["blueprint"] = recipe.Id,
                ["blueprint_name"] = types.TryGetValue(recipe.Id, out var blueprint) ? blueprint.Name : "",
                ["activity"] = "manufacturing",
                ["product"] = recipe.Product,
                ["quantity"] = recipe.Batch,
                ["alpha"] = recipe.Skills.All(skill => alpha_levels.TryGetValue(skill.Id, out var level) && level > 0 && skill.Level <= level),
                ["materials"] = materials
            });
        }

        var result = new JsonObject { ["items"] = items, ["recipes"] = recipe_rows, ["origins"] = origin_list, ["prices_at"] = Market_taken_at, ["alpha_known"] = alpha_levels.Count > 0, ["taxes"] = new JsonObject { ["production"] = production_rate, ["sell"] = sell_rate } };
        if (Is_debug)
        {
            Write_debug("production_graph.json", result);
            var report = new JsonArray();
            foreach (var entry in raw_groups.OrderBy(e => e.Key.Origin == Other_origin).ThenBy(e => e.Key.Origin).ThenByDescending(e => e.Value.Count))
            {
                var examples = new JsonArray();
                foreach (var name in entry.Value.Take(3)) examples.Add(JsonValue.Create(name));
                report.Add(new JsonObject
                {
                    ["group"] = entry.Key.Group,
                    ["category"] = entry.Key.Category,
                    ["origin"] = entry.Key.Origin,
                    ["count"] = entry.Value.Count,
                    ["examples"] = examples
                });
            }
            Write_debug("raw_groups.json", report);
        }
        return result;
    }

    private static Dictionary<string, string> Read_origins()
    {
        var path = Path.Combine(Static_dir, "origins.json");
        var result = new Dictionary<string, string>();
        if (!File.Exists(path))
        {
            Console.WriteLine($"WARNING: {path} not found, all raw items are placed in \"{Other_origin}\"");
            return result;
        }
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var entry in document.RootElement.EnumerateObject())
            result[entry.Name] = entry.Value.GetString() ?? Other_origin;
        return result;
    }

    private static Dictionary<int, int> Calc_tiers(Dictionary<int, int[]> inputs)
    {
        var tiers = new Dictionary<int, int>();
        var in_progress = new HashSet<int>();

        int Tier_of(int id)
        {
            if (tiers.TryGetValue(id, out var known)) return known;
            if (!inputs.TryGetValue(id, out var materials)) return 0;
            if (!in_progress.Add(id)) return 0;
            var tier = 0;
            foreach (var material in materials) tier = Math.Max(tier, Tier_of(material) + 1);
            in_progress.Remove(id);
            tiers[id] = tier;
            return tier;
        }

        foreach (var id in inputs.Keys) Tier_of(id);
        return tiers;
    }

    private static Dictionary<int, int> Read_type_groups(string path, HashSet<int> wanted)
    {
        var result = new Dictionary<int, int>();
        For_each_line(path, root =>
        {
            var id = root.GetProperty("_key").GetInt32();
            if (wanted.Contains(id) && root.TryGetProperty("groupID", out var group)) result[id] = group.GetInt32();
        });
        return result;
    }

    private static Dictionary<int, (string Name, int Category)> Read_groups(string path)
    {
        var result = new Dictionary<int, (string Name, int Category)>();
        For_each_line(path, root =>
        {
            var category = root.TryGetProperty("categoryID", out var id) ? id.GetInt32() : 0;
            result[root.GetProperty("_key").GetInt32()] = (Read_en_name(root), category);
        });
        return result;
    }

    private static Dictionary<int, string> Read_names(string path)
    {
        var result = new Dictionary<int, string>();
        For_each_line(path, root => result[root.GetProperty("_key").GetInt32()] = Read_en_name(root));
        return result;
    }

    private static string Read_en_name(JsonElement root)
    {
        return root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.Object && name.TryGetProperty("en", out var en)
            ? en.GetString() ?? ""
            : "";
    }

    private static string Render_production_graph(JsonObject graph)
    {
        Directory.CreateDirectory(Debug_dir);
        var path = Path.Combine(Debug_dir, "production_graph.html");
        File.WriteAllText(path, Graph_template.Replace("__DATA__", graph.ToJsonString()));
        return path;
    }

    private const string Graph_template = """
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8">
<title>Схема производства</title>
<style>
html,body{margin:0;height:100%;overflow:hidden;font-family:"Segoe UI",Arial,sans-serif;font-size:13px;color:#1f2933;background:#f4f5f7}
#bar{position:fixed;top:0;left:0;right:0;height:44px;box-sizing:border-box;display:flex;gap:10px;align-items:center;padding:0 12px;background:#fff;border-bottom:1px solid #d0d5db;z-index:5}
#search{width:260px;padding:5px 8px;font-size:13px;border:1px solid #b8c0cc;border-radius:4px}
#suggest{position:fixed;top:42px;left:12px;width:340px;max-height:340px;overflow:auto;background:#fff;border:1px solid #b8c0cc;display:none;z-index:6}
#suggest div{padding:5px 8px;cursor:pointer}
#suggest div.active,#suggest div:hover{background:#e3edfc}
#suggest small{color:#6b7785;margin-left:6px}
button{padding:5px 10px;font-size:13px;border:1px solid #b8c0cc;border-radius:4px;background:#f8f9fb;cursor:pointer}
button:hover{background:#e9edf3}
label{display:flex;align-items:center;gap:4px;white-space:nowrap}
#info{position:fixed;left:0;right:0;bottom:0;box-sizing:border-box;max-height:90px;overflow:auto;padding:6px 12px;background:#fff;border-top:1px solid #d0d5db;z-index:5;line-height:1.4}
svg{position:fixed;top:0;left:0;width:100%;height:100%;cursor:grab}
svg.drag{cursor:grabbing}
.edge{fill:none;stroke:#9aa5b1;stroke-width:1.3}
.edge.on{stroke:#2563eb;stroke-width:2.2}
.edge.off{opacity:.15}
.qty.alt{fill:#9aa5b1;font-style:italic}
.need{font-size:10.5px;font-weight:600;fill:#1f2933;pointer-events:none}
.qty{font-size:10px;fill:#52606d;paint-order:stroke;stroke:#f4f5f7;stroke-width:3px;text-anchor:middle}
.node rect.box{fill:#fff;stroke:#7b8794;stroke-width:1.2;cursor:pointer}
.node.center rect.box{stroke:#d97706;stroke-width:3}
.node.more rect.box{stroke-dasharray:4 3}
.node.off{opacity:.3}
.name{font-size:12.5px;font-weight:600;fill:#1f2933;pointer-events:none}
.sub{font-size:10.5px;fill:#6b7785;pointer-events:none}
.mark rect{fill:#fff;stroke:#52606d;stroke-width:1;cursor:pointer}
.mark:hover rect{fill:#e3edfc}
.mark text{font-size:10px;fill:#1f2933;text-anchor:middle;pointer-events:none}
.clone rect{stroke-width:1}
.clone text{font-size:11px;font-weight:700;text-anchor:middle;pointer-events:none}
.clone.alpha rect{fill:#dcfce7;stroke:#15803d}
.clone.alpha text{fill:#15803d}
.clone.omega rect{fill:#fee2e2;stroke:#b91c1c}
.clone.omega text{fill:#b91c1c}
.link{font-size:10px;fill:#2563eb;cursor:pointer;text-anchor:end}
#side{position:fixed;top:52px;right:12px;width:240px;max-height:calc(100vh - 150px);overflow:auto;z-index:4;display:flex;flex-direction:column;gap:8px}
#legend,#summary{display:flex;flex-direction:column;gap:3px;padding:6px 8px;background:rgba(255,255,255,.94);border:1px solid #d0d5db;border-radius:4px;font-size:12px}
#summary .row{display:flex;justify-content:space-between;gap:8px}
#summary .row span:last-child{font-variant-numeric:tabular-nums}
#summary .head{font-weight:700;margin-top:4px}
#legend div{display:flex;align-items:center;gap:6px}
#legend i{display:inline-block;width:14px;height:14px;border-radius:3px;border:1px solid}
.band-label{font-size:12px;font-weight:700}
#legend b,#summary b{font-size:11px;color:#6b7785;margin-top:2px}
.price,.need{white-space:pre}
.price{font-size:10.5px;fill:#52606d;pointer-events:none}
.p-sell{fill:#dc2626;font-weight:600}
.p-buy{fill:#15803d;font-weight:600}
.p-made{fill:#1f2933;font-weight:600}
#summary .sell{color:#dc2626;font-weight:600}
#summary .buy{color:#15803d;font-weight:600}
.title{font-size:12.5px;font-weight:700;fill:#1f2933;pointer-events:none}
.title-sub{font-size:10.5px;fill:#52606d;pointer-events:none}
.container rect{cursor:pointer}
.rawline{fill:none;stroke:#64748b;stroke-width:1;opacity:.5}
.rawline.hot{stroke:#2563eb;stroke-width:2;opacity:1}
.rawlayer.dim .rawline{opacity:.08}
.rawlayer.dim .rawlabel{opacity:.15}
.rawlabel{font-size:9.5px;fill:#334155;paint-order:stroke;stroke:#f4f5f7;stroke-width:3px;text-anchor:end;pointer-events:none}
.rawlabel.hot{font-weight:700;fill:#1d4ed8}
.glabel{font-size:11px;font-weight:700}
.tname{font-size:11.5px;font-weight:700;fill:#1f2933;pointer-events:none}
.tnum{font-size:10.5px;fill:#52606d;pointer-events:none}
.tnum.r{text-anchor:end}
.tnum.sell{fill:#dc2626;font-weight:600}
.tnum.buy{fill:#15803d;font-weight:600}
#contracts{position:fixed;top:44px;left:0;right:0;bottom:0;background:#f4f5f7;z-index:7;display:none;flex-direction:column}
#contracts.on{display:flex}
#c_bar{display:flex;gap:10px;align-items:center;padding:8px 12px;background:#fff;border-bottom:1px solid #d0d5db;flex-wrap:wrap}
#c_search{flex:1;min-width:220px;max-width:420px;padding:5px 8px;font-size:13px;border:1px solid #b8c0cc;border-radius:4px}
#c_bar select{padding:5px 6px;font-size:13px;border:1px solid #b8c0cc;border-radius:4px;background:#fff}
#c_count{color:#6b7785;margin-left:auto}
#c_body,#i_body{flex:1;display:flex;min-height:0}
#c_table,#i_table{flex:1;min-width:300px;overflow:auto}
#c_split,#i_split{flex:none;width:7px;cursor:col-resize;background:#d0d5db}
#c_split:hover,#c_split.drag,#i_split:hover,#i_split.drag{background:#2563eb}
#c_detail,#i_side{flex:none;width:640px;min-width:280px;overflow:auto;background:#fff;padding:12px 14px}
#contracts table{border-collapse:collapse;table-layout:fixed}
#contracts th.sortable{cursor:pointer;user-select:none}
#contracts th.sortable:hover{background:#e1e7ef}
#contracts th{position:sticky;top:0;background:#eef1f5;text-align:left;font-weight:600;padding:5px 8px;border-bottom:1px solid #d0d5db;white-space:nowrap}
#contracts td{padding:4px 8px;border-bottom:1px solid #e3e7ec;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
#contracts td.wrap{white-space:normal;word-break:break-word;overflow:visible}
#contracts .rz{position:absolute;top:0;right:0;width:6px;height:100%;cursor:col-resize}
#contracts .rz:hover{background:#2563eb55}
#contracts td.n,#contracts th.n{text-align:right}
#contracts tr.row{cursor:pointer}
#contracts tr.row:hover{background:#e3edfc}
#contracts tr.sel{background:#cfe0fb}
#contracts tr.hit td{background:#fff7d6}
#contracts .pos{color:#15803d;font-weight:600}
#contracts .neg{color:#dc2626;font-weight:600}
#contracts .tag{display:inline-block;min-width:16px;text-align:center;font-weight:700;font-size:11px;border-radius:4px;border:1px solid;padding:0 4px}
#contracts .tag.alpha{color:#15803d;background:#dcfce7;border-color:#15803d}
#contracts .tag.omega{color:#b91c1c;background:#fee2e2;border-color:#b91c1c}
#contracts .tag.hybrid{color:#6d28d9;background:#ede9fe;border-color:#6d28d9}
#contracts .tag.warn{color:#92400e;background:#fef3c7;border-color:#b45309}
#contracts .link{color:#2563eb;cursor:pointer;text-decoration:underline;font-size:inherit;text-anchor:start}
#c_detail h3,#i_side h3{margin:0 0 6px;font-size:15px}
#c_detail .kv,#i_side .kv{display:grid;grid-template-columns:170px 1fr;gap:2px 10px;margin-bottom:12px}
#c_detail .kv span:nth-child(odd),#i_side .kv span:nth-child(odd){color:#6b7785}
#i_side details{margin-top:10px}
#i_side summary{cursor:pointer;font-weight:600}
#i_side .bad{padding:3px 0;border-bottom:1px solid #e3e7ec;word-break:break-word}
#c_empty{padding:40px;text-align:center;color:#6b7785;font-size:15px}
#drop{position:fixed;inset:0;background:rgba(37,99,235,.12);border:3px dashed #2563eb;display:none;z-index:20;align-items:center;justify-content:center;font-size:22px;color:#1d4ed8;pointer-events:none}
#drop.on{display:flex}
#hint{position:fixed;top:50%;left:0;right:0;text-align:center;color:#6b7785;font-size:15px;pointer-events:none}
</style>
</head>
<body>
<div id="bar">
<input id="search" type="text" placeholder="Название предмета" autocomplete="off">
<button id="back">Назад</button>
<button id="reset">Свернуть</button>
<button id="full">Развернуть уровень</button>
<button id="fit">По размеру</button>
<button id="mode">Вид: вложенный</button>
<button id="tiles">Плитки: площадь</button>
<button id="tab">Анализ</button>
<button id="open">Файл…</button>
<input id="file" type="file" accept=".json,application/json" style="display:none">
<span id="stamp" style="margin-left:auto;color:#6b7785"></span>
<label>Штук <input id="amount" type="number" min="0" step="any" value="1" style="width:90px;padding:4px 6px"></label>
<label><input id="hubs" type="checkbox">Скрывать массовое сырьё</label>
</div>
<div id="suggest"></div>
<div id="hint">Введите название предмета</div>
<svg id="svg"><g id="view"></g></svg>
<div id="side"><div id="summary"></div><div id="legend"></div></div>
<div id="info"></div>
<div id="contracts">
<div id="c_bar">
<select id="c_kind"><option value="contracts">Контракты</option><option value="items">Список предметов</option></select>
<select id="c_list"></select>
<input id="c_search" type="text" placeholder="Предмет, продавец или номер контракта" autocomplete="off">
<select id="c_sort"><option value="net">По чистой прибыли</option><option value="price">По цене</option><option value="alpha">По чистой α</option><option value="date">По дате</option></select>
<select id="c_clone"><option value="all">Все клоны</option><option value="alpha">Только α</option><option value="usable">α и гибриды</option><option value="omega">Только Ω</option></select>
<label><input id="c_exact" type="checkbox">без неточных</label>
<span id="c_count"></span>
</div>
<div id="c_empty">Перетащите сюда файл contracts_view.json или items_analysis.json из Data/Debug или нажмите «Файл…»</div>
<div id="c_body" style="display:none"><div id="c_table"></div><div id="c_split"></div><div id="c_detail"></div></div>
<div id="i_body" style="display:none"><div id="i_table"></div><div id="i_split"></div><div id="i_side"></div></div>
</div>
<div id="drop">Отпустите файл, чтобы открыть</div>
<script>
const DATA = __DATA__;
const NODE_W = 230;
const NODE_H = 68;
const COL_GAP = 130;
const ROW_GAP = 14;
const USES_LIMIT = 30;
const HUB_USES = 200;
const MAX_NODES = 600;
const RAW_W = 724;
const TILE_GAP = 4;
const TILE_ROW_H = 24;
const TILE_MIN_H = 44;
const CARD_MIN_H = 72;
const MIN_INNER = 300;
const MIN_CHILD_W = 340;
const TILE_CHAR_W = 7.2;
const TILE_PAD_W = 16;
const GROUP_H = 18;
const GROUP_GAP = 8;
const PAD = 12;
const TITLE_H = 48;
const INNER_GAP = 30;
const PORT_W = 18;
const MIN_E_W = 330;
const CHILD_GAP = 10;
const GLOBAL_H = 60;
const LINES_GAP = 170;
const MAX_OPEN = 120;
const SVG_NS = 'http://www.w3.org/2000/svg';
const OTHER_ORIGIN = 'Прочее';
const OTHER_COLOR = { fill: '#e5e7eb', stroke: '#6b7280' };
const ORIGIN_PALETTE = [
  { fill: '#ede9fe', stroke: '#7c3aed' },
  { fill: '#fce7f3', stroke: '#db2777' },
  { fill: '#ccfbf1', stroke: '#0f766e' },
  { fill: '#ffedd5', stroke: '#9a3412' },
  { fill: '#e0e7ff', stroke: '#4338ca' },
  { fill: '#ecfccb', stroke: '#4d7c0f' }
];
const BAND_LABEL_ROWS = 0.5;
const BAND_GAP_ROWS = 0.5;
 
const items = new Map();
const recipes = new Map();
const users = new Map();
let max_tier = 1;
for (const item of DATA.items) {
  items.set(item.id, item);
  max_tier = Math.max(max_tier, item.tier);
}
for (const recipe of DATA.recipes) {
  if (!recipes.has(recipe.product)) recipes.set(recipe.product, []);
  recipes.get(recipe.product).push(recipe);
  for (const material of recipe.materials) {
    if (!users.has(material.id)) users.set(material.id, new Map());
    if (!users.get(material.id).has(recipe.product)) users.get(material.id).set(recipe.product, recipe);
  }
}
const users_sorted = new Map();
for (const [id, map] of users) {
  users_sorted.set(id, [...map.values()].sort((a, b) => items.get(a.product).name.localeCompare(items.get(b.product).name)));
}
 
const svg = document.getElementById('svg');
const view = document.getElementById('view');
const info = document.getElementById('info');
const hint = document.getElementById('hint');
const hubs = document.getElementById('hubs');
const amount_input = document.getElementById('amount');
const search = document.getElementById('search');
const suggest = document.getElementById('suggest');
 
let tile_mode = 'area';
let focus_request = null;
const occurrences = new Map();
let state = null;
let trail = [];
let tf = { x: 0, y: 0, k: 1 };
let layout_box = { width: 1, height: 1 };
let edge_els = [];
let node_els = new Map();
let current_tree = { demand: new Map(), flow: new Map() };
let mode = 'nested';
const unit_cache = new Map();
const cost_cache = new Map();
const TAX_RATE = (DATA.taxes && DATA.taxes.production) || 0;
const SELL_TAX = (DATA.taxes && DATA.taxes.sell) || 0;
const FLAG_RANK = { '': 0, '~': 1, '?': 2 };
 
function origin_color(label) {
  const index = DATA.origins.indexOf(label);
  return label === OTHER_ORIGIN || index < 0 ? OTHER_COLOR : ORIGIN_PALETTE[index % ORIGIN_PALETTE.length];
}
 
function origin_of(id) {
  return items.get(id).origin || OTHER_ORIGIN;
}
 
function item_color(item) {
  return recipes.has(item.id) ? tier_color(item.tier) : origin_color(origin_of(item.id));
}
 
function tier_color(tier) {
  if (tier <= 0) return OTHER_COLOR;
  const step = Math.min(40, 190 / Math.max(1, max_tier - 1));
  const hue = 205 - (tier - 1) * step;
  const dark = tier % 2 === 0;
  return {
    fill: `hsl(${hue}, 72%, ${dark ? 82 : 90}%)`,
    stroke: `hsl(${hue}, 55%, ${dark ? 38 : 45}%)`
  };
}
 
function paint_legend() {
  const legend = document.getElementById('legend');
  legend.textContent = '';
  const add = (color, text) => {
    const row = document.createElement('div');
    const chip = document.createElement('i');
    chip.style.background = color.fill;
    chip.style.borderColor = color.stroke;
    row.appendChild(chip);
    row.appendChild(document.createTextNode(text));
    legend.appendChild(row);
  };
  const title = text => {
    const row = document.createElement('b');
    row.textContent = text;
    legend.appendChild(row);
  };
  if (DATA.origins.length) {
    title('Откуда сырьё');
    for (const origin of DATA.origins) add(origin_color(origin), origin);
  }
  if (ALPHA_KNOWN) {
    title('Клон для производства');
    const alpha = document.createElement('div');
    alpha.textContent = 'α — хватает навыков альфа-клона';
    alpha.style.color = '#15803d';
    legend.appendChild(alpha);
    const omega = document.createElement('div');
    omega.textContent = 'Ω — нужен омега-клон';
    omega.style.color = '#b91c1c';
    legend.appendChild(omega);
  }
  title('Ярус производства');
  for (let tier = 1; tier <= max_tier; tier++) add(tier_color(tier), 'ярус ' + tier);
}
 
function amount_value() {
  const value = parseFloat(amount_input.value);
  return value >= 0 ? value : 0;
}
 
function format(value) {
  const digits = value >= 100 ? 0 : value >= 1 ? 2 : 4;
  return value.toLocaleString('ru-RU', { maximumFractionDigits: digits });
}
 
function money(value) {
  if (!(value > 0)) return '—';
  if (value >= 1e15) return value.toExponential(2).replace('e+', '×10^');
  for (const [limit, divisor, suffix] of [[1e12, 1e12, ' трлн'], [1e9, 1e9, ' млрд'], [1e6, 1e6, ' млн'], [1e4, 1e3, ' тыс']]) {
    if (value >= limit) return (value / divisor).toLocaleString('ru-RU', { maximumFractionDigits: 2 }) + suffix;
  }
  return value.toLocaleString('ru-RU', { maximumFractionDigits: 2 });
}
 
function sell_now(id) {
  return (items.get(id).buy || 0) * (1 - SELL_TAX / 100);
}
 
function buy_now(id) {
  return items.get(id).sell || 0;
}
 
function production_cost(id, busy) {
  if (cost_cache.has(id)) return cost_cache.get(id);
  const recipe = recipe_of(id);
  if (!recipe) return null;
  const guard = busy || new Set();
  if (guard.has(id)) return { cost: 0, flag: '?' };
  guard.add(id);
  let cost = 0;
  let flag = '';
  let base = 0;
  for (const material of recipe.materials) {
    base += material.quantity * (items.get(material.id).adjusted || 0);
    let price = buy_now(material.id);
    let mark = '';
    if (!(price > 0)) {
      const made = recipes.has(material.id) ? production_cost(material.id, guard) : null;
      if (made && made.flag !== '?' && made.cost > 0) {
        price = made.cost;
        mark = made.flag || '~';
      } else {
        price = 0;
        mark = '?';
      }
    }
    cost += material.quantity / recipe.quantity * price;
    if (FLAG_RANK[mark] > FLAG_RANK[flag]) flag = mark;
  }
  cost += base * TAX_RATE / 100 / recipe.quantity;
  guard.delete(id);
  const result = { cost, flag };
  cost_cache.set(id, result);
  return result;
}
 
function price_parts(id, amount, per_unit) {
  const tail = per_unit ? '/шт' : '';
  return [
    { text: 'sell ' + money(sell_now(id) * amount) + tail, cls: 'p-sell' },
    { text: '  buy ' + money(buy_now(id) * amount) + tail, cls: 'p-buy' }
  ];
}
 
function made_part(id, amount, per_unit) {
  const made = production_cost(id);
  if (!made) return null;
  const sign = made.flag === '?' ? '≥' : made.flag === '~' ? '≈' : '';
  const value = made.cost * amount;
  return { text: ' · произв. ' + (value > 0 ? sign + money(value) : '—') + (per_unit ? '/шт' : ''), cls: 'p-made' };
}
 
function add_parts(parent, x, y, parts, base) {
  const text = el('text', { class: base, x, y }, parent);
  for (const part of parts) {
    if (!part) continue;
    const span = document.createElementNS(SVG_NS, 'tspan');
    span.setAttribute('class', part.cls);
    span.textContent = part.text;
    text.appendChild(span);
  }
  return text;
}
 
function compute_demand() {
  const demand = new Map();
  const flow = new Map();
  const order = [];
  const seen = new Set();
  const busy = new Set();
  const visit = id => {
    if (seen.has(id) || busy.has(id)) return;
    busy.add(id);
    const recipe = recipe_of(id);
    if (recipe) for (const material of recipe.materials) visit(material.id);
    busy.delete(id);
    seen.add(id);
    order.push(id);
  };
  visit(state.center);
  demand.set(state.center, amount_value());
  for (let i = order.length - 1; i >= 0; i--) {
    const id = order[i];
    const recipe = recipe_of(id);
    if (!recipe) continue;
    const runs = (demand.get(id) || 0) / recipe.quantity;
    for (const material of recipe.materials) {
      const amount = runs * material.quantity;
      demand.set(material.id, (demand.get(material.id) || 0) + amount);
      flow.set(material.id + '>' + id, amount);
    }
  }
  return { demand, flow };
}
 
function origin_rank(origin) {
  return origin === OTHER_ORIGIN ? 1e6 : DATA.origins.indexOf(origin);
}
 
function paint_summary(tree) {
  const box = document.getElementById('summary');
  box.textContent = '';
  const title = document.createElement('b');
  title.textContent = 'Сырьё на ' + format(amount_value()) + ' шт';
  box.appendChild(title);
  let total_sell = 0;
  let total_buy = 0;
  for (const [id, value] of tree.demand) {
    if (recipes.has(id)) continue;
    total_sell += sell_now(id) * value;
    total_buy += buy_now(id) * value;
  }
  const totals = document.createElement('div');
  const buy_span = document.createElement('span');
  buy_span.className = 'buy';
  buy_span.textContent = 'купить всё: ' + money(total_buy);
  const sell_span = document.createElement('span');
  sell_span.className = 'sell';
  sell_span.textContent = '  продать всё: ' + money(total_sell);
  totals.appendChild(buy_span);
  totals.appendChild(sell_span);
  box.appendChild(totals);
  const groups = new Map();
  for (const [id, value] of tree.demand) {
    if (recipes.has(id)) continue;
    const origin = origin_of(id);
    if (!groups.has(origin)) groups.set(origin, []);
    groups.get(origin).push({ id, value });
  }
  for (const origin of [...groups.keys()].sort((a, b) => origin_rank(a) - origin_rank(b))) {
    const head = document.createElement('div');
    head.className = 'head';
    head.style.color = origin_color(origin).stroke;
    head.textContent = origin;
    box.appendChild(head);
    for (const entry of groups.get(origin).sort((a, b) => b.value - a.value)) {
      const row = document.createElement('div');
      row.className = 'row';
      const name = document.createElement('span');
      name.textContent = items.get(entry.id).name;
      const value = document.createElement('span');
      value.textContent = format(entry.value);
      row.appendChild(name);
      row.appendChild(value);
      box.appendChild(row);
    }
  }
}
 
function new_state(center) {
  return { center, up: new Set(), down: new Set(), all: new Set(), choice: new Map(), open: new Set([String(center)]) };
}
 
function users_of(id) {
  return users_sorted.get(id) || [];
}
 
function is_hub(id) {
  return users_of(id).length >= HUB_USES;
}
 
function recipe_of(id) {
  const list = recipes.get(id);
  if (!list) return null;
  return list[state.choice.get(id) || 0];
}
 
function open_up(id, depth) {
  if (depth <= 0 || !recipes.has(id)) return;
  state.up.add(id);
  for (const material of recipe_of(id).materials) open_up(material.id, depth - 1);
}
 
function open_up_all(id, seen) {
  if (seen.has(id) || !recipes.has(id) || seen.size > MAX_NODES) return;
  seen.add(id);
  state.up.add(id);
  for (const material of recipe_of(id).materials) {
    if (hubs.checked && is_hub(material.id)) continue;
    open_up_all(material.id, seen);
  }
}
 
function select(id, push) {
  if (push && state) trail.push(state.center);
  state = new_state(id);
  open_up(id, 2);
  state.down.add(id);
  history.replaceState(null, '', '#' + id);
  hint.style.display = 'none';
  render(true);
  set_info(id);
}
 
function build_view() {
  const nodes = new Map();
  const edges = new Map();
  const queue = [];
 
  const add_node = (id, extra) => {
    if (nodes.has(id)) return;
    nodes.set(id, Object.assign({ id, kind: 'item' }, extra || {}));
    queue.push(id);
  };
  const add_edge = (from, to, quantity) => {
    const key = from + '>' + to;
    if (!edges.has(key)) edges.set(key, { from, to, quantity });
  };
 
  add_node(state.center);
  while (queue.length && nodes.size <= MAX_NODES) {
    const id = queue.shift();
    if (state.up.has(id)) {
      const recipe = recipe_of(id);
      if (recipe) {
        for (const material of recipe.materials) {
          if (hubs.checked && is_hub(material.id) && material.id !== state.center) continue;
          add_node(material.id);
          add_edge(material.id, id, material.quantity);
        }
      }
    }
    if (state.down.has(id)) {
      const list = users_of(id);
      const limit = state.all.has(id) ? list.length : USES_LIMIT;
      for (const recipe of list.slice(0, limit)) {
        const current = recipe_of(recipe.product);
        if (!current.materials.some(m => m.id === id)) state.choice.set(recipe.product, recipes.get(recipe.product).indexOf(recipe));
        const material = recipe_of(recipe.product).materials.find(m => m.id === id);
        add_node(recipe.product);
        add_edge(id, recipe.product, material.quantity);
      }
      if (list.length > limit) {
        const more_id = 'more:' + id;
        nodes.set(more_id, { id: more_id, kind: 'more', parent: id, rest: list.length - limit });
        edges.set(id + '>' + more_id, { from: id, to: more_id, quantity: null });
      }
    }
  }
  return { nodes, edges };
}
 
function node_label(node) {
  return node.kind === 'more' ? 'ещё ' + node.rest : items.get(node.id).name;
}
 
function layout(graph) {
  const nodes = [...graph.nodes.values()];
  const is_raw = id => graph.nodes.get(id).kind === 'item' && !recipes.has(id);
  const has_raw = nodes.some(n => is_raw(n.id));
  const incoming = new Map();
  const outgoing = new Map();
  for (const node of nodes) {
    incoming.set(node.id, []);
    outgoing.set(node.id, []);
  }
  for (const edge of graph.edges.values()) {
    outgoing.get(edge.from).push(edge.to);
    incoming.get(edge.to).push(edge.from);
  }
 
  const col = new Map();
  const busy = new Set();
  const depth = id => {
    if (col.has(id)) return col.get(id);
    if (busy.has(id)) return 0;
    busy.add(id);
    let d = 0;
    for (const from of incoming.get(id)) if (!is_raw(from)) d = Math.max(d, depth(from) + 1);
    busy.delete(id);
    col.set(id, d);
    return d;
  };
  for (const node of nodes) {
    if (is_raw(node.id)) col.set(node.id, -1);
    else depth(node.id);
  }
  const floor = has_raw ? 0 : -Infinity;
  for (const node of nodes) {
    if (is_raw(node.id)) continue;
    const has_input = incoming.get(node.id).some(from => !is_raw(from));
    if (!has_input && outgoing.get(node.id).length > 0) {
      col.set(node.id, Math.max(floor, Math.min(...outgoing.get(node.id).map(to => col.get(to))) - 1));
    }
  }
  const first = Math.min(...nodes.map(n => col.get(n.id)));
 
  const columns = new Map();
  for (const node of nodes) {
    const c = col.get(node.id) - first;
    col.set(node.id, c);
    if (!columns.has(c)) columns.set(c, []);
    columns.get(c).push(node.id);
  }
  const keys = [...columns.keys()].sort((a, b) => a - b);
  const label_of = id => node_label(graph.nodes.get(id));
  const origin_order = id => {
    const origin = origin_of(id);
    return origin === OTHER_ORIGIN ? 1e6 : DATA.origins.indexOf(origin);
  };
  for (const key of keys) columns.get(key).sort((a, b) => label_of(a).localeCompare(label_of(b)));
  if (has_raw) columns.get(0).sort((a, b) => origin_order(a) - origin_order(b) || label_of(a).localeCompare(label_of(b)));
 
  const pos = new Map();
  const reindex = list => list.forEach((id, i) => pos.set(id, i - (list.length - 1) / 2));
  const place_raw = list => {
    let row = 0;
    let current = null;
    for (const id of list) {
      const origin = origin_of(id);
      if (origin !== current) {
        row += (current === null ? 0 : BAND_GAP_ROWS) + BAND_LABEL_ROWS;
        current = origin;
      }
      pos.set(id, row);
      row += 1;
    }
    const mid = (pos.get(list[0]) + pos.get(list[list.length - 1])) / 2;
    for (const id of list) pos.set(id, pos.get(id) - mid);
  };
  const place = (key, list) => (has_raw && key === 0 ? place_raw(list) : reindex(list));
  for (const key of keys) place(key, columns.get(key));
 
  const sweep = (order, neighbors) => {
    for (const key of order) {
      const list = columns.get(key);
      const score = new Map();
      for (const id of list) {
        const near = neighbors.get(id);
        score.set(id, near.length ? near.reduce((s, x) => s + pos.get(x), 0) / near.length : pos.get(id));
      }
      if (has_raw && key === 0) list.sort((a, b) => origin_order(a) - origin_order(b) || score.get(a) - score.get(b));
      else list.sort((a, b) => score.get(a) - score.get(b));
      place(key, list);
    }
  };
  for (let i = 0; i < 4; i++) {
    sweep(keys.slice(1), incoming);
    sweep(keys.slice(0, -1).reverse(), outgoing);
  }
 
  const places = new Map();
  let max_x = 0;
  let min_x = 0;
  let min_y = Infinity;
  let max_y = -Infinity;
  for (const key of keys) {
    for (const id of columns.get(key)) {
      const x = key * (NODE_W + COL_GAP);
      const y = pos.get(id) * (NODE_H + ROW_GAP);
      places.set(id, { x, y });
      max_x = Math.max(max_x, x + NODE_W);
      min_y = Math.min(min_y, y);
      max_y = Math.max(max_y, y + NODE_H);
    }
  }
 
  const bands = [];
  if (has_raw) {
    const groups = new Map();
    for (const id of columns.get(0)) {
      const origin = origin_of(id);
      if (!groups.has(origin)) groups.set(origin, []);
      groups.get(origin).push(places.get(id).y);
    }
    for (const [origin, ys] of groups) {
      const top = Math.min(...ys) - 26;
      const bottom = Math.max(...ys) + NODE_H + 10;
      bands.push({ origin, x: -14, y: top, width: NODE_W + 28, height: bottom - top, count: ys.length });
      min_x = -14;
      min_y = Math.min(min_y, top);
      max_y = Math.max(max_y, bottom);
    }
  }
  layout_box = { left: min_x, width: max_x - min_x, height: max_y - min_y, top: min_y };
  return { places, bands };
}
 
function el(tag, attrs, parent) {
  const element = document.createElementNS(SVG_NS, tag);
  for (const name in attrs) element.setAttribute(name, attrs[name]);
  if (parent) parent.appendChild(element);
  return element;
}
 
function cut(text, length) {
  return text.length > length ? text.slice(0, length - 1) + '…' : text;
}
 
const ALPHA_KNOWN = DATA.alpha_known === true;
 
function recipe_for(id) {
  const list = recipes.get(id);
  if (!list) return null;
  return list[(state && state.choice.get(id)) || 0];
}
 
function add_clone(parent, x, y, recipe) {
  if (!ALPHA_KNOWN || !recipe) return;
  const kind = recipe.alpha ? 'alpha' : 'omega';
  const group = el('g', { class: 'clone ' + kind, transform: `translate(${x},${y})` }, parent);
  el('rect', { width: 18, height: 16, rx: 4 }, group);
  const letter = el('text', { x: 9, y: 12 }, group);
  letter.textContent = recipe.alpha ? 'α' : 'Ω';
  const hint = el('title', {}, group);
  hint.textContent = recipe.alpha ? 'Можно производить на альфа-клоне' : 'Только омега-клон';
}
 
function chain_clone(id) {
  const seen = new Set();
  let omega = 0;
  const walk = current => {
    if (seen.has(current) || !recipes.has(current)) return;
    seen.add(current);
    const recipe = recipe_for(current);
    if (!recipe.alpha) omega++;
    for (const material of recipe.materials) walk(material.id);
  };
  walk(id);
  return { total: seen.size, omega };
}
 
function add_mark(parent, x, y, text, on_click) {
  const width = 14 + text.length * 6;
  const group = el('g', { class: 'mark' }, parent);
  el('rect', { x: x - width / 2, y: y - 8, width, height: 16, rx: 8 }, group);
  const label = el('text', { x, y: y + 3.5 }, group);
  label.textContent = text;
  group.addEventListener('click', event => {
    event.stopPropagation();
    on_click();
  });
}
 
function render(fit) {
  if (mode === 'graph') render_graph(fit);
  else render_nested(fit);
}
 
function render_graph(fit) {
  cost_cache.clear();
  const graph = build_view();
  const tree = compute_demand();
  current_tree = tree;
  const { places, bands } = layout(graph);
  view.textContent = '';
  edge_els = [];
  node_els = new Map();
 
  const band_layer = el('g', {}, view);
  for (const band of bands) {
    const color = origin_color(band.origin);
    el('rect', { x: band.x, y: band.y, width: band.width, height: band.height, rx: 8, fill: color.fill, 'fill-opacity': 0.6, stroke: color.stroke, 'stroke-dasharray': '5 4' }, band_layer);
    const label = el('text', { class: 'band-label', x: band.x + 10, y: band.y + 17, fill: color.stroke }, band_layer);
    label.textContent = band.origin + ' · ' + band.count;
  }
  const edge_layer = el('g', {}, view);
  const node_layer = el('g', {}, view);
 
  for (const edge of graph.edges.values()) {
    const a = places.get(edge.from);
    const b = places.get(edge.to);
    const x1 = a.x + NODE_W;
    const y1 = a.y + NODE_H / 2;
    const x2 = b.x;
    const y2 = b.y + NODE_H / 2;
    const dx = Math.max(40, Math.abs(x2 - x1) / 2);
    const path = el('path', { class: 'edge', d: `M${x1} ${y1} C${x1 + dx} ${y1} ${x2 - dx} ${y2} ${x2} ${y2}` }, edge_layer);
    let label = null;
    if (edge.quantity !== null) {
      const flow = tree.flow.get(edge.from + '>' + edge.to);
      label = el('text', { class: flow === undefined ? 'qty alt' : 'qty', x: (x1 + x2) / 2, y: (y1 + y2) / 2 - 3 }, edge_layer);
      label.textContent = flow === undefined ? '×' + edge.quantity : format(flow);
    }
    edge_els.push({ edge, path, label });
  }
 
  for (const node of graph.nodes.values()) {
    const place = places.get(node.id);
    const group = el('g', { class: 'node', transform: `translate(${place.x},${place.y})` }, node_layer);
    node_els.set(node.id, group);
 
    if (node.kind === 'more') {
      group.classList.add('more');
      el('rect', { class: 'box', width: NODE_W, height: NODE_H, rx: 6 }, group);
      const name = el('text', { class: 'name', x: 20, y: 20 }, group);
      name.textContent = 'ещё ' + node.rest + ' предметов';
      const sub = el('text', { class: 'sub', x: 20, y: 36 }, group);
      sub.textContent = 'нажмите, чтобы показать все';
      group.addEventListener('click', () => {
        state.all.add(node.parent);
        render(false);
      });
      continue;
    }
 
    const item = items.get(node.id);
    const has_recipe = recipes.has(node.id);
    if (node.id === state.center) group.classList.add('center');
 
    const box = el('rect', { class: 'box', width: NODE_W, height: NODE_H, rx: 6 }, group);
    const color = item_color(item);
    box.style.fill = color.fill;
    if (node.id !== state.center) box.style.stroke = color.stroke;
    const name = el('text', { class: 'name', x: 20, y: 20 }, group);
    name.textContent = cut(item.name, has_recipe && ALPHA_KNOWN ? 22 : 27);
    if (has_recipe) add_clone(group, NODE_W - 26, 6, recipe_for(node.id));
    const sub = el('text', { class: 'sub', x: 20, y: 36 }, group);
    sub.textContent = has_recipe ? cut(item.group || '', 24) + (item.group ? ' · ' : '') + 'ярус ' + item.tier : cut(item.group || '', 30);
    const here = tree.demand.get(node.id);
    if (here !== undefined) {
      const need = el('text', { class: 'need', x: 20, y: 50 }, group);
      need.textContent = 'нужно: ' + format(here);
    }
    add_parts(group, 20, 63, price_parts(node.id, here === undefined ? 1 : here, here === undefined), 'price');
    const title = el('title', {}, group);
    title.textContent = item.name + '\n' + (item.group || '') + (item.category ? ' / ' + item.category : '') + (has_recipe ? '\nярус ' + item.tier : '\nсырьё: ' + origin_of(node.id));
 
    group.addEventListener('click', () => {
      if (node.id !== state.center) select(node.id, true);
    });
    group.addEventListener('mouseenter', () => {
      highlight(node.id);
      set_info(node.id);
    });
    group.addEventListener('mouseleave', () => {
      highlight(null);
      set_info(state.center);
    });
 
    if (has_recipe) {
      const opened = state.up.has(node.id);
      const count = recipe_of(node.id).materials.length;
      add_mark(group, 0, NODE_H / 2, opened ? '−' : '+' + count, () => {
        if (opened) state.up.delete(node.id);
        else state.up.add(node.id);
        render(false);
      });
      const variants = recipes.get(node.id).length;
      if (variants > 1) {
        const link = el('text', { class: 'link', x: NODE_W - 8, y: 14 }, group);
        link.textContent = 'рецепт ' + ((state.choice.get(node.id) || 0) + 1) + '/' + variants;
        link.addEventListener('click', event => {
          event.stopPropagation();
          state.choice.set(node.id, ((state.choice.get(node.id) || 0) + 1) % variants);
          render(false);
        });
      }
    }
    const user_count = users_of(node.id).length;
    if (user_count > 0) {
      const opened = state.down.has(node.id);
      add_mark(group, NODE_W, NODE_H / 2, opened ? '−' : '+' + user_count, () => {
        if (opened) state.down.delete(node.id);
        else state.down.add(node.id);
        render(false);
      });
    }
  }
 
  paint_summary(tree);
  if (fit) fit_view();
  else apply();
}
 
function unit_raw(id, busy) {
  if (unit_cache.has(id)) return unit_cache.get(id);
  const result = new Map();
  const recipe = recipe_of(id);
  if (!recipe) {
    result.set(id, 1);
    unit_cache.set(id, result);
    return result;
  }
  const guard = busy || new Set();
  if (guard.has(id)) return result;
  guard.add(id);
  for (const material of recipe.materials) {
    const scale = material.quantity / recipe.quantity;
    for (const [raw_id, value] of unit_raw(material.id, guard)) result.set(raw_id, (result.get(raw_id) || 0) + value * scale);
  }
  guard.delete(id);
  unit_cache.set(id, result);
  return result;
}
 
function build_occurrence(id, demand, path) {
  const node = { id, path, demand, open: state.open.has(path), raws: [], children: [], recipe: recipe_of(id) };
  const cyclic = path.split('/').slice(0, -1).includes(String(id));
  if (!node.recipe || !node.open || cyclic) {
    node.open = false;
    return node;
  }
  const runs = demand / node.recipe.quantity;
  for (const material of node.recipe.materials) {
    const amount = runs * material.quantity;
    if (recipes.has(material.id)) node.children.push(build_occurrence(material.id, amount, path + '/' + material.id));
    else if (!(hubs.checked && is_hub(material.id))) node.raws.push({ id: material.id, amount });
  }
  node.raws.sort((a, b) => origin_rank(origin_of(a.id)) - origin_rank(origin_of(b.id)) || b.amount - a.amount);
  node.children.sort((a, b) => items.get(b.id).tier - items.get(a.id).tier || items.get(a.id).name.localeCompare(items.get(b.id).name));
  if (!node.raws.length && !node.children.length) node.open = false;
  return node;
}
 
function layout_rows(node) {
  const half = (RAW_W - TILE_GAP) / 2;
  node.tiles = [];
  node.labels = [];
  let y = 0;
  for (const group of node.groups) {
    node.labels.push({ origin: group.origin, x: 0, y, count: group.items.length });
    y += GROUP_H;
    group.items.forEach((raw, index) => {
      node.tiles.push({ id: raw.id, amount: raw.amount, x: (index % 2) * (half + TILE_GAP), y: y + Math.floor(index / 2) * (TILE_ROW_H + TILE_GAP), w: half, h: TILE_ROW_H });
    });
    y += Math.ceil(group.items.length / 2) * (TILE_ROW_H + TILE_GAP) - TILE_GAP + GROUP_GAP;
  }
  node.raw_h = y - GROUP_GAP;
}
 
function raw_min_w(id, amount) {
  return Math.ceil(Math.max(
    items.get(id).name.length * TILE_CHAR_W + format(amount).length * 6 + TILE_PAD_W + 14,
    (('buy ' + money(buy_now(id) * amount)).length + ('sell ' + money(sell_now(id) * amount)).length) * 5.9 + TILE_PAD_W + 10
  ));
}
 
function card_min_w(id) {
  return Math.ceil(Math.max(190, items.get(id).name.length * TILE_CHAR_W + TILE_PAD_W + (ALPHA_KNOWN ? 30 : 0)));
}
 
function tile_weight(id, amount) {
  const made = production_cost(id);
  return Math.max(buy_now(id) * amount, made ? made.cost * amount : 0, 1e-9);
}
 
function layout_pack(list, width) {
  const sorted = list.slice().sort((a, b) => b.weight - a.weight);
  const rows = [];
  let row = [];
  let used = 0;
  for (const tile of sorted) {
    if (row.length && used + tile.min_w + TILE_GAP > width) {
      rows.push(row);
      row = [];
      used = 0;
    }
    used += tile.min_w + (row.length ? TILE_GAP : 0);
    row.push(tile);
  }
  if (row.length) rows.push(row);
  const total = sorted.reduce((sum, t) => sum + t.weight, 0);
  const extra = 24 * rows.length + 60;
  const placed = [];
  let y = 0;
  for (const members of rows) {
    const row_weight = members.reduce((sum, t) => sum + t.weight, 0);
    const base = Math.max(TILE_MIN_H, ...members.map(t => t.min_h));
    const height = Math.round(base + extra * row_weight / total);
    const free = Math.max(0, width - TILE_GAP * (members.length - 1) - members.reduce((sum, t) => sum + t.min_w, 0));
    let x = 0;
    members.forEach((tile, index) => {
      const tile_w = index === members.length - 1 ? width - x : Math.floor(tile.min_w + free * tile.weight / row_weight);
      placed.push(Object.assign({}, tile, { x, y, w: tile_w, h: height }));
      x += tile_w + TILE_GAP;
    });
    y += height + TILE_GAP;
  }
  return { tiles: placed, height: rows.length ? y - TILE_GAP : 0 };
}
 
function measure_unified(node, width) {
  const inner = Math.max(MIN_INNER, (width || RAW_W + PAD * 2) - PAD * 2);
  const list = [];
  for (const raw of node.raws) list.push({ kind: 'raw', id: raw.id, amount: raw.amount, weight: tile_weight(raw.id, raw.amount), min_w: raw_min_w(raw.id, raw.amount), min_h: TILE_MIN_H });
  const opened = [];
  for (const child of node.children) {
    if (child.open) opened.push(child);
    else list.push({ kind: 'card', node: child, id: child.id, amount: child.demand, weight: tile_weight(child.id, child.demand), min_w: card_min_w(child.id), min_h: CARD_MIN_H });
  }
  const pack = layout_pack(list, inner);
  node.tiles = pack.tiles;
  node.tiles_h = pack.height;
  node.labels = [];
 
  const cols = Math.max(1, Math.min(opened.length, Math.floor((inner + CHILD_GAP) / (MIN_CHILD_W + CHILD_GAP))));
  const col_w = Math.floor((inner - (cols - 1) * CHILD_GAP) / cols);
  for (const child of opened) measure(child, col_w + PAD * 2);
  const heights = new Array(cols).fill(0);
  node.open_children = opened.slice().sort((a, b) => b.h - a.h);
  for (const child of node.open_children) {
    let col = 0;
    for (let i = 1; i < cols; i++) if (heights[i] < heights[col]) col = i;
    child.col = col;
    child.off_x = col * (col_w + CHILD_GAP);
    child.off_y = heights[col];
    heights[col] += child.h + CHILD_GAP;
  }
  const kids_h = opened.length ? Math.max(...heights) - CHILD_GAP : 0;
  node.body_h = pack.height + (pack.height && kids_h ? CHILD_GAP : 0) + kids_h;
  node.w = inner + PAD * 2;
  node.h = TITLE_H + PAD * 2 + node.body_h;
}
 
function place_unified(node, x, y) {
  node.x = x;
  node.y = y;
  const top = y + TITLE_H + PAD;
  node.chips = [];
  for (const tile of node.tiles) {
    if (tile.kind === 'raw') {
      node.chips.push({ id: tile.id, amount: tile.amount, w: tile.w, h: tile.h, x: x + PAD + tile.x, y: top + tile.y, ax: x });
    } else {
      const child = tile.node;
      child.x = x + PAD + tile.x;
      child.y = top + tile.y;
      child.w = tile.w;
      child.h = tile.h;
      child.tile = true;
      child.ax = x;
    }
  }
  const cy = top + node.tiles_h + (node.tiles_h && node.open_children.length ? CHILD_GAP : 0);
  for (const child of node.open_children) {
    child.ax = x;
    place(child, x + PAD + child.off_x, cy + child.off_y);
  }
}
 
function layout_raws(node) {
  if (!node.raws.length) {
    node.raw_w = 0;
    node.raw_h = 0;
    node.tiles = [];
    node.labels = [];
    return;
  }
  node.raw_w = RAW_W;
  layout_rows(node);
}
 
function measure(node, width) {
  if (!node.open) {
    node.w = NODE_W;
    node.h = NODE_H;
    return;
  }
  if (tile_mode === 'area') {
    measure_unified(node, width);
    return;
  }
  for (const child of node.children) measure(child);
  node.groups = [];
  for (const raw of node.raws) {
    const origin = origin_of(raw.id);
    let group = node.groups[node.groups.length - 1];
    if (!group || group.origin !== origin) {
      group = { origin, items: [] };
      node.groups.push(group);
    }
    group.items.push(raw);
  }
  layout_raws(node);
  node.child_w = Math.max(0, ...node.children.map(c => c.w));
  node.child_h = node.children.reduce((sum, c) => sum + c.h, 0) + Math.max(0, node.children.length - 1) * CHILD_GAP;
  node.body_h = Math.max(node.raw_h, node.child_h);
  node.w = Math.max(MIN_E_W, PAD * 2 + node.raw_w + (node.raw_w && node.child_w ? INNER_GAP : 0) + node.child_w + PORT_W);
  node.h = TITLE_H + PAD * 2 + node.body_h;
}
 
function place(node, x, y) {
  if (node.open && tile_mode === 'area') {
    place_unified(node, x, y);
    return;
  }
  node.x = x;
  node.y = y;
  if (!node.open) return;
  const top = y + TITLE_H + PAD;
  const ry = top + (node.body_h - node.raw_h) / 2;
  node.labels = node.labels.map(label => ({ origin: label.origin, count: label.count, x: x + PAD, y: ry + label.y }));
  node.chips = node.tiles.map(tile => ({ id: tile.id, amount: tile.amount, w: tile.w, h: tile.h, x: x + PAD + tile.x, y: ry + tile.y, ax: x + PAD }));
  const cx = x + PAD + node.raw_w + (node.raw_w && node.child_w ? INNER_GAP : 0);
  let cy = top + (node.body_h - node.child_h) / 2;
  for (const child of node.children) {
    place(child, cx, cy);
    cy += child.h + CHILD_GAP;
  }
  node.port = { x: x + node.w, y: top + node.body_h / 2 };
}
 
function out_point(node) {
  return node.open ? node.port : { x: node.x + node.w, y: node.y + node.h / 2 };
}
 
function curve(x1, y1, x2, y2) {
  const dx = Math.max(40, Math.abs(x2 - x1) / 2);
  return `M${x1} ${y1} C${x1 + dx} ${y1} ${x2 - dx} ${y2} ${x2} ${y2}`;
}
 
function toggle_open(node) {
  const opening = !state.open.has(node.path);
  if (opening) state.open.add(node.path);
  else state.open.delete(node.path);
  focus_request = { path: node.path, fit: opening };
  render(false);
}
 
function focus_node(request) {
  const node = occurrences.get(request.path);
  if (!node) return false;
  const width = window.innerWidth - 250 - 40;
  const height = window.innerHeight - 44 - 100 - 20;
  const k = request.fit ? Math.max(0.2, Math.min(1, width / node.w, height / node.h)) : tf.k;
  tf = {
    k,
    x: (window.innerWidth - 250) / 2 - (node.x + node.w / 2) * k,
    y: 44 + 10 + height / 2 - (node.y + node.h / 2) * k
  };
  apply();
  return true;
}
 
function open_next_level() {
  const root = build_occurrence(state.center, amount_value(), String(state.center));
  const frontier = [];
  const walk = node => {
    if (node.open) node.children.forEach(walk);
    else if (node.recipe && !node.path.split('/').slice(0, -1).includes(String(node.id))) frontier.push(node.path);
  };
  walk(root);
  for (const path of frontier) {
    if (state.open.size >= MAX_OPEN) break;
    state.open.add(path);
  }
}
 
function draw_title(node, parent) {
  const item = items.get(node.id);
  const color = item_color(item);
  const group = el('g', { class: 'container', transform: `translate(${node.x},${node.y})` }, parent);
  const box = el('rect', { width: node.w, height: node.h, rx: 10, fill: color.fill, 'fill-opacity': 0.55, stroke: color.stroke, 'stroke-width': node.path === String(state.center) ? 3 : 1.5 }, group);
  box.addEventListener('click', () => toggle_open(node));
  box.addEventListener('dblclick', () => select(node.id, true));
  box.addEventListener('mouseenter', () => set_info(node.id, node.demand));
  box.addEventListener('mouseleave', () => set_info(state.center));
  const name = el('text', { class: 'title', x: PAD, y: 15 }, group);
  name.textContent = cut(item.name, Math.floor((node.w - 70) / 7.5));
  add_parts(group, PAD, 43, price_parts(node.id, node.demand, false).concat([made_part(node.id, node.demand, false)]), 'price');
  const sub = el('text', { class: 'title-sub', x: PAD, y: 28 }, group);
  sub.textContent = cut((item.group ? item.group + ' · ' : '') + 'ярус ' + item.tier + ' · нужно: ' + format(node.demand) + ' · выход ×' + node.recipe.quantity, Math.floor((node.w - (ALPHA_KNOWN ? 70 : 30)) / 5.6));
  add_clone(group, node.w - 40, 22, node.recipe);
  const variants = recipes.get(node.id).length;
  if (variants > 1) {
    const link = el('text', { class: 'link', x: node.w - 38, y: 15 }, group);
    link.textContent = 'рецепт ' + ((state.choice.get(node.id) || 0) + 1) + '/' + variants;
    link.addEventListener('click', event => {
      event.stopPropagation();
      state.choice.set(node.id, ((state.choice.get(node.id) || 0) + 1) % variants);
      render(false);
    });
  }
  add_mark(group, node.w - 18, 16, '−', () => toggle_open(node));
}
 
function draw_card(node, parent, targets) {
  const item = items.get(node.id);
  const group = el('g', { class: 'node', transform: `translate(${node.x},${node.y})` }, parent);
  const box = el('rect', { class: 'box', width: NODE_W, height: NODE_H, rx: 6 }, group);
  const color = item_color(item);
  box.style.fill = color.fill;
  box.style.stroke = color.stroke;
  const name = el('text', { class: 'name', x: 12, y: 19 }, group);
  name.textContent = cut(item.name, ALPHA_KNOWN ? 25 : 30);
  add_clone(group, NODE_W - 26, 5, node.recipe);
  const sub = el('text', { class: 'sub', x: 12, y: 33 }, group);
  sub.textContent = cut((item.group ? item.group + ' · ' : '') + 'ярус ' + item.tier, 36);
  add_parts(group, 12, 47, [{ text: 'нужно: ' + format(node.demand), cls: '' }, made_part(node.id, node.demand, false)], 'need');
  add_parts(group, 12, 61, price_parts(node.id, node.demand, false), 'price');
  group.addEventListener('click', () => toggle_open(node));
  group.addEventListener('dblclick', () => select(node.id, true));
  group.addEventListener('mouseenter', () => set_info(node.id, node.demand));
  group.addEventListener('mouseleave', () => set_info(state.center));
  add_mark(group, NODE_W, NODE_H / 2, '+' + node.recipe.materials.length, () => toggle_open(node));
  targets.push({ kind: 'card', id: node.id, node, x: node.x, y: node.y + NODE_H / 2 });
}
 
function draw_card_tile(node, parent, targets) {
  const item = items.get(node.id);
  const group = el('g', { class: 'node', transform: `translate(${node.x},${node.y})` }, parent);
  const box = el('rect', { class: 'box', width: node.w, height: node.h, rx: 6 }, group);
  const color = item_color(item);
  box.style.fill = color.fill;
  box.style.stroke = color.stroke;
  const name = el('text', { class: 'tname', x: 8, y: 17 }, group);
  name.textContent = item.name;
  add_clone(group, node.w - 26, 4, node.recipe);
  const need = el('text', { class: 'tnum', x: 8, y: 33 }, group);
  need.textContent = 'нужно: ' + format(node.demand) + ' · ярус ' + item.tier;
  const buy_text = el('text', { class: 'tnum buy', x: 8, y: 49 }, group);
  buy_text.textContent = 'buy ' + money(buy_now(node.id) * node.demand);
  const sell_text = el('text', { class: 'tnum r sell', x: node.w - 8, y: 49 }, group);
  sell_text.textContent = 'sell ' + money(sell_now(node.id) * node.demand);
  const made = made_part(node.id, node.demand, false);
  if (made) {
    const made_text = el('text', { class: 'tnum', x: 8, y: 64 }, group);
    made_text.textContent = made.text.replace(' · ', '');
  }
  group.addEventListener('click', () => toggle_open(node));
  group.addEventListener('dblclick', () => select(node.id, true));
  group.addEventListener('mouseenter', () => set_info(node.id, node.demand));
  group.addEventListener('mouseleave', () => set_info(state.center));
  add_mark(group, node.w - 22, node.h - 12, '+' + node.recipe.materials.length, () => toggle_open(node));
  targets.push({ kind: 'card', id: node.id, node, x: node.ax, y: node.y + node.h / 2 });
}
 
function draw_chip(chip, parent, targets) {
  const item = items.get(chip.id);
  const color = origin_color(origin_of(chip.id));
  const group = el('g', { class: 'node', transform: `translate(${chip.x},${chip.y})` }, parent);
  const box = el('rect', { class: 'box', width: chip.w, height: chip.h, rx: 5 }, group);
  box.style.fill = color.fill;
  box.style.stroke = color.stroke;
  const sell = money(sell_now(chip.id) * chip.amount);
  const buy = money(buy_now(chip.id) * chip.amount);
  if (tile_mode === 'rows') {
    const name = el('text', { class: 'tname', x: 8, y: 16 }, group);
    name.textContent = item.name;
    const need = el('text', { class: 'tnum r', x: chip.w - 150, y: 16 }, group);
    need.textContent = format(chip.amount);
    const sell_text = el('text', { class: 'tnum r sell', x: chip.w - 78, y: 16 }, group);
    sell_text.textContent = sell;
    const buy_text = el('text', { class: 'tnum r buy', x: chip.w - 8, y: 16 }, group);
    buy_text.textContent = buy;
  } else {
    const name = el('text', { class: 'tname', x: 8, y: 17 }, group);
    name.textContent = item.name;
    const need = el('text', { class: 'tnum r', x: chip.w - 8, y: 17 }, group);
    need.textContent = format(chip.amount);
    const buy_text = el('text', { class: 'tnum buy', x: 8, y: 34 }, group);
    buy_text.textContent = 'buy ' + buy;
    const sell_text = el('text', { class: 'tnum r sell', x: chip.w - 8, y: 34 }, group);
    sell_text.textContent = 'sell ' + sell;
  }
  const hint = el('title', {}, group);
  hint.textContent = item.name + '\n' + format(chip.amount) + '\nsell ' + sell + ' · buy ' + buy;
  group.addEventListener('mouseenter', () => set_info(chip.id, chip.amount));
  group.addEventListener('mouseleave', () => set_info(state.center));
  targets.push({ kind: 'chip', id: chip.id, amount: chip.amount, x: chip.ax, y: chip.y + chip.h / 2 });
}
 
function draw_tree(node, layers, targets) {
  occurrences.set(node.path, node);
  if (!node.open) {
    if (node.tile) draw_card_tile(node, layers.cards, targets);
    else draw_card(node, layers.cards, targets);
    return;
  }
  draw_title(node, layers.containers);
  for (const label of node.labels) {
    const color = origin_color(label.origin);
    const text = el('text', { class: 'glabel', x: label.x, y: label.y + 12, fill: color.stroke }, layers.containers);
    text.textContent = label.origin + ' · ' + label.count;
  }
  for (const chip of node.chips) draw_chip(chip, layers.cards, targets);
  for (const child of node.children) {
    draw_tree(child, layers, targets);
    if (tile_mode === 'area') continue;
    const from = out_point(child);
    el('path', { class: 'edge', d: curve(from.x, from.y, node.port.x, node.port.y) }, layers.lines);
  }
  if (tile_mode !== 'area') el('circle', { cx: node.port.x - 4, cy: node.port.y, r: 5, fill: '#fff', stroke: '#52606d', 'stroke-width': 1.5 }, layers.cards);
}
 
function render_nested(fit) {
  unit_cache.clear();
  cost_cache.clear();
  occurrences.clear();
  const tree = compute_demand();
  current_tree = tree;
  view.textContent = '';
  edge_els = [];
  node_els = new Map();
 
  const groups = new Map();
  for (const [id, value] of tree.demand) {
    if (recipes.has(id) || (hubs.checked && is_hub(id) && id !== state.center)) continue;
    const origin = origin_of(id);
    if (!groups.has(origin)) groups.set(origin, []);
    groups.get(origin).push({ id, value });
  }
  const globals = [];
  const bands = [];
  let gy = 0;
  for (const origin of [...groups.keys()].sort((a, b) => origin_rank(a) - origin_rank(b))) {
    const top = gy;
    gy += 24;
    for (const entry of groups.get(origin).sort((a, b) => b.value - a.value)) {
      globals.push({ id: entry.id, value: entry.value, x: 0, y: gy });
      gy += GLOBAL_H + 8;
    }
    bands.push({ origin, y: top, height: gy - top });
    gy += 12;
  }
  const global_h = Math.max(0, gy - 12);
 
  const is_item = recipes.has(state.center);
  const root = is_item ? build_occurrence(state.center, amount_value(), String(state.center)) : null;
  const root_x = NODE_W + 14 + LINES_GAP;
  if (root) {
    root.open = true;
    if (!root.recipe) root.open = false;
    if (tile_mode === 'area') {
      let best = null;
      for (const width of [RAW_W + PAD * 2, 1050, 1400, 1800, 2300]) {
        measure(root, width);
        const score = Math.abs(Math.log(root.h / (root.w * 0.65)));
        if (!best || score < best.score) best = { width, score };
      }
      measure(root, best.width);
    } else {
      measure(root);
    }
    place(root, root_x, -root.h / 2);
  }
  const shift = -global_h / 2;
 
  const layers = {
    bands: el('g', {}, view),
    containers: el('g', {}, view),
    lines: el('g', {}, view),
    raw: el('g', { class: 'rawlayer' }, view),
    cards: el('g', {}, view)
  };
  const hot = el('g', {}, view);
  const targets = [];
 
  for (const band of bands) {
    const color = origin_color(band.origin);
    el('rect', { x: -14, y: band.y + shift, width: NODE_W + 28, height: band.height, rx: 8, fill: color.fill, 'fill-opacity': 0.6, stroke: color.stroke, 'stroke-dasharray': '5 4' }, layers.bands);
    const label = el('text', { class: 'band-label', x: -4, y: band.y + shift + 17, fill: color.stroke }, layers.bands);
    label.textContent = band.origin + ' · ' + groups.get(band.origin).length;
  }
 
  if (root) draw_tree(root, layers, targets);
 
  const draw_line = (parent, card, target, amount, hot_line) => {
    const x1 = card.x + NODE_W;
    const y1 = card.y + shift + GLOBAL_H / 2;
    el('path', { class: 'rawline' + (hot_line ? ' hot' : ''), d: curve(x1, y1, target.x, target.y) }, parent);
    const label = el('text', { class: 'rawlabel' + (hot_line ? ' hot' : ''), x: target.x - 6, y: target.y - 3 }, parent);
    label.textContent = format(amount);
  };
  const amount_for = (target, raw_id) => {
    if (target.kind === 'chip') return target.id === raw_id ? target.amount : 0;
    return (unit_raw(target.id).get(raw_id) || 0) * target.node.demand;
  };
 
  const first_level = [];
  if (root && root.open) {
    for (const chip of root.chips) first_level.push({ kind: 'chip', id: chip.id, amount: chip.amount, x: chip.ax, y: chip.y + chip.h / 2 });
    for (const child of root.children) first_level.push({ kind: 'card', id: child.id, node: child, x: tile_mode === 'area' ? child.ax : child.x, y: child.y + child.h / 2 });
  }
 
  for (const card of globals) {
    for (const target of first_level) {
      const amount = amount_for(target, card.id);
      if (amount > 0) draw_line(layers.raw, card, target, amount, false);
    }
  }
 
  for (const card of globals) {
    const item = items.get(card.id);
    const color = origin_color(origin_of(card.id));
    const group = el('g', { class: 'node', transform: `translate(${card.x},${card.y + shift})` }, layers.cards);
    const box = el('rect', { class: 'box', width: NODE_W, height: GLOBAL_H, rx: 6 }, group);
    box.style.fill = color.fill;
    box.style.stroke = color.stroke;
    const name = el('text', { class: 'name', x: 12, y: 19 }, group);
    name.textContent = cut(item.name, 30);
    const need = el('text', { class: 'need', x: 12, y: 34 }, group);
    need.textContent = 'всего: ' + format(card.value);
    add_parts(group, 12, 49, price_parts(card.id, card.value, false), 'price');
    group.addEventListener('mouseenter', () => {
      set_info(card.id, card.value);
      layers.raw.classList.add('dim');
      for (const target of targets) {
        const amount = amount_for(target, card.id);
        if (amount > 0) draw_line(hot, card, target, amount, true);
      }
    });
    group.addEventListener('mouseleave', () => {
      set_info(state.center);
      layers.raw.classList.remove('dim');
      hot.textContent = '';
    });
  }
 
  const top = Math.min(shift, root ? -root.h / 2 : 0);
  const bottom = Math.max(shift + global_h, root ? root.h / 2 : 0);
  const right = root ? root.x + root.w : NODE_W;
  layout_box = { left: -14, width: right + 14, top, height: Math.max(1, bottom - top) };
  paint_summary(tree);
  const request = focus_request;
  focus_request = null;
  if (fit) fit_view();
  else if (!(request && focus_node(request))) apply();
}
 
function highlight(id) {
  const near = new Set([id]);
  for (const entry of edge_els) {
    const connected = id !== null && (entry.edge.from === id || entry.edge.to === id);
    if (connected) {
      near.add(entry.edge.from);
      near.add(entry.edge.to);
    }
    entry.path.classList.toggle('on', connected);
    entry.path.classList.toggle('off', id !== null && !connected);
  }
  for (const [node_id, group] of node_els) group.classList.toggle('off', id !== null && !near.has(node_id));
}
 
function set_info(id, need) {
  info.textContent = '';
  const item = items.get(id);
  if (!item) return;
  const head = document.createElement('div');
  head.textContent = item.name + ' — ' + (item.group || 'группа не указана') + (item.category ? ' / ' + item.category : '') + (recipes.has(id) ? ' · ярус ' + item.tier : ' · сырьё')
    + ((need !== undefined ? need : current_tree.demand.get(id)) !== undefined ? ' · нужно ' + format(need !== undefined ? need : current_tree.demand.get(id)) : '');
  info.appendChild(head);
  const unit = price_parts(id, 1, true).map(part => part.text.trim()).join(', ');
  const made_unit = made_part(id, 1, true);
  const price_line = document.createElement('div');
  price_line.textContent = 'Цена за 1 шт: ' + unit + (made_unit ? made_unit.text.replace(' · произв.', '; производство (материалы по рынку + налог):') : '');
  info.appendChild(price_line);
  const list = recipes.get(id);
  if (!list) {
    const raw = document.createElement('div');
    raw.textContent = 'Не производится по чертежам. Откуда: ' + origin_of(id) + '. Используется в ' + users_of(id).length + ' рецептах.';
    info.appendChild(raw);
    return;
  }
  const recipe = state && state.center === id ? recipe_of(id) : list[(state && state.choice.get(id)) || 0];
  const line = document.createElement('div');
  line.textContent = (recipe.blueprint_name || 'Чертёж ' + recipe.blueprint) + ': выход ×' + recipe.quantity + '; материалы: '
    + recipe.materials.map(m => items.get(m.id).name + ' ×' + m.quantity).join(', ');
  info.appendChild(line);
  if (ALPHA_KNOWN) {
    const clone = document.createElement('div');
    const chain = chain_clone(id);
    clone.textContent = 'Клон: ' + (recipe.alpha ? 'α, этот чертёж доступен альфе' : 'Ω, нужен омега-клон')
      + '; вся цепочка: ' + (chain.omega === 0 ? 'можно целиком на α' : 'омега нужна для ' + chain.omega + ' из ' + chain.total + ' производимых предметов');
    info.appendChild(clone);
  }
}
 
function apply() {
  view.setAttribute('transform', `translate(${tf.x},${tf.y}) scale(${tf.k})`);
}
 
function fit_view() {
  const width = window.innerWidth - 40 - 250;
  const height = window.innerHeight - 44 - 100 - 20;
  const k = Math.max(0.1, Math.min(1.2, width / layout_box.width, height / layout_box.height));
  tf = {
    k,
    x: (window.innerWidth - 250 - layout_box.width * k) / 2 - layout_box.left * k,
    y: 44 + 10 + (height - layout_box.height * k) / 2 - layout_box.top * k
  };
  apply();
}
 
svg.addEventListener('wheel', event => {
  event.preventDefault();
  const factor = event.deltaY < 0 ? 1.12 : 1 / 1.12;
  const k = Math.min(3, Math.max(0.05, tf.k * factor));
  tf.x = event.clientX - (event.clientX - tf.x) * (k / tf.k);
  tf.y = event.clientY - (event.clientY - tf.y) * (k / tf.k);
  tf.k = k;
  apply();
}, { passive: false });
 
let drag = null;
svg.addEventListener('mousedown', event => {
  if (event.target.closest('.node')) return;
  drag = { x: event.clientX - tf.x, y: event.clientY - tf.y };
  svg.classList.add('drag');
});
window.addEventListener('mousemove', event => {
  if (!drag) return;
  tf.x = event.clientX - drag.x;
  tf.y = event.clientY - drag.y;
  apply();
});
window.addEventListener('mouseup', () => {
  drag = null;
  svg.classList.remove('drag');
});
 
let matches = [];
let active = 0;
 
function paint_matches() {
  suggest.textContent = '';
  matches.forEach((item, i) => {
    const row = document.createElement('div');
    row.className = i === active ? 'active' : '';
    row.textContent = item.name;
    const small = document.createElement('small');
    small.textContent = item.group || '';
    row.appendChild(small);
    row.addEventListener('mousedown', event => {
      event.preventDefault();
      choose(item.id);
    });
    suggest.appendChild(row);
  });
  suggest.style.display = matches.length ? 'block' : 'none';
}
 
function choose(id) {
  search.value = items.get(id).name;
  matches = [];
  paint_matches();
  select(id, true);
}
 
search.addEventListener('input', () => {
  const query = search.value.trim().toLowerCase();
  active = 0;
  if (!query) {
    matches = [];
    paint_matches();
    return;
  }
  const starts = [];
  const inside = [];
  for (const item of DATA.items) {
    const name = item.name.toLowerCase();
    if (name.startsWith(query)) starts.push(item);
    else if (name.includes(query)) inside.push(item);
  }
  matches = starts.concat(inside).slice(0, 15);
  paint_matches();
});
 
search.addEventListener('keydown', event => {
  if (event.key === 'ArrowDown' && matches.length) {
    active = (active + 1) % matches.length;
    paint_matches();
    event.preventDefault();
  } else if (event.key === 'ArrowUp' && matches.length) {
    active = (active + matches.length - 1) % matches.length;
    paint_matches();
    event.preventDefault();
  } else if (event.key === 'Enter' && matches.length) {
    choose(matches[active].id);
  } else if (event.key === 'Escape') {
    matches = [];
    paint_matches();
  }
});
 
search.addEventListener('blur', () => {
  matches = [];
  paint_matches();
});
 
document.getElementById('back').addEventListener('click', () => {
  if (trail.length) select(trail.pop(), false);
});
document.getElementById('reset').addEventListener('click', () => {
  if (state) select(state.center, false);
});
document.getElementById('full').addEventListener('click', () => {
  if (!state) return;
  if (mode === 'graph') open_up_all(state.center, new Set());
  else open_next_level();
  render(true);
});
document.getElementById('mode').addEventListener('click', event => {
  mode = mode === 'nested' ? 'graph' : 'nested';
  event.target.textContent = 'Вид: ' + (mode === 'nested' ? 'вложенный' : 'граф');
  document.getElementById('full').textContent = mode === 'nested' ? 'Развернуть уровень' : 'Всё дерево вверх';
  if (state) render(true);
});
document.getElementById('tiles').addEventListener('click', event => {
  tile_mode = tile_mode === 'rows' ? 'area' : 'rows';
  event.target.textContent = 'Плитки: ' + (tile_mode === 'rows' ? 'строки' : 'площадь');
  if (state && mode === 'nested') render(true);
});
document.getElementById('fit').addEventListener('click', () => {
  if (state) fit_view();
});
amount_input.addEventListener('input', () => {
  if (!state) return;
  render(false);
  set_info(state.center);
});
hubs.addEventListener('change', () => {
  if (state) render(true);
});
window.addEventListener('resize', () => {
  if (state) fit_view();
  refit_tables();
});
 
const stamp = document.getElementById('stamp');
if (DATA.prices_at) {
  const minutes = Math.round((Date.now() / 1000 - DATA.prices_at) / 60);
  stamp.textContent = 'цены: ' + (minutes < 90 ? minutes + ' мин назад' : new Date(DATA.prices_at * 1000).toLocaleString('ru-RU'))
    + ' · ' + (TAX_RATE > 0 ? 'налог производства ' + TAX_RATE.toLocaleString('ru-RU', { maximumFractionDigits: 2 }) + '%' : 'налог производства не учтён')
    + ' · ' + (SELL_TAX > 0 ? 'налог продажи ' + SELL_TAX.toLocaleString('ru-RU', { maximumFractionDigits: 2 }) + '%' : 'налог продажи не учтён');
} else {
  stamp.textContent = 'цены: нет данных';
}
const LIST_NAMES = {
  auction_profit_now: 'Аукционы · сейчас',
  auction_profit_tomorrow: 'Аукционы · завтра',
  item_exchange_profit_now: 'Обмен · сейчас',
  item_exchange_profit_tomorrow: 'Обмен · завтра'
};
const TYPE_NAMES = { auction: 'аукцион', item_exchange: 'обмен' };
const blueprint_product = new Map();
const blueprint_alpha = new Map();
for (const list of recipes.values())
  for (const recipe of list) {
    blueprint_product.set(recipe.blueprint, recipe.product);
    blueprint_alpha.set(recipe.blueprint, recipe.alpha === true);
  }
const contracts_panel = document.getElementById('contracts');
const c_list = document.getElementById('c_list');
const c_search = document.getElementById('c_search');
const c_sort = document.getElementById('c_sort');
const c_clone = document.getElementById('c_clone');
const c_exact = document.getElementById('c_exact');
const c_count = document.getElementById('c_count');
const c_table = document.getElementById('c_table');
const c_detail = document.getElementById('c_detail');
const c_empty = document.getElementById('c_empty');
const c_kind = document.getElementById('c_kind');
const i_body = document.getElementById('i_body');
const i_table = document.getElementById('i_table');
const i_side = document.getElementById('i_side');
const c_body = document.getElementById('c_body');
const tab_button = document.getElementById('tab');
let contracts_data = null;
let contract_rows = new Map();
let selected_contract = null;
let items_data = null;
let item_rows = [];
let selected_item = null;
let item_sort = null;
 
function h(tag, text, cls, parent) {
  const node = document.createElement(tag);
  if (text !== undefined && text !== null) node.textContent = text;
  if (cls) node.className = cls;
  if (parent) parent.appendChild(node);
  return node;
}
 
function signed(value, parent, tag) {
  const cell = h(tag || 'td', (value > 0 ? '+' : value < 0 ? '−' : '') + money(Math.abs(value)), (tag ? '' : 'n ') + (value > 0 ? 'pos' : value < 0 ? 'neg' : ''), parent);
  return cell;
}
 
function contract_split(entries, original_runs) {
  const split = { kind: 'none', a_now: 0, a_tom: 0, o_now: 0, o_tom: 0, a_count: 0, o_count: 0 };
  for (const item of entries) {
    if (!item.is_included || item.profit_now === undefined) continue;
    const runs = item.is_copy ? Math.max(item.runs, 1) : original_runs;
    const multiplier = item.quantity * runs;
    const is_alpha = blueprint_alpha.get(item.type_id) === true;
    let counted = false;
    if (item.profit_now > 0) {
      if (is_alpha) split.a_now += item.profit_now * multiplier;
      else split.o_now += item.profit_now * multiplier;
      counted = true;
    }
    if (item.profit_tomorrow > 0) {
      if (is_alpha) split.a_tom += item.profit_tomorrow * multiplier;
      else split.o_tom += item.profit_tomorrow * multiplier;
      counted = true;
    }
    if (counted) {
      if (is_alpha) split.a_count++;
      else split.o_count++;
    }
  }
  split.kind = split.a_count && split.o_count ? 'hybrid' : split.a_count ? 'alpha' : split.o_count ? 'omega' : 'none';
  return split;
}
 
function clone_tag(kind, parent) {
  if (!ALPHA_KNOWN || kind === 'none') return;
  const text = kind === 'alpha' ? 'α' : kind === 'omega' ? 'Ω' : 'α+Ω';
  h('span', text, 'tag ' + kind, parent).title = kind === 'alpha' ? 'Все прибыльные чертежи доступны альфе' : kind === 'omega' ? 'Все прибыльные чертежи только для омеги' : 'Часть чертежей для альфы, часть только для омеги';
}
 
function load_contracts(data) {
  contracts_data = data;
  contract_rows = new Map();
  c_list.textContent = '';
  const original_runs = data.original_runs || 5;
  const all = new Map();
  for (const key of Object.keys(LIST_NAMES)) {
    const rows = (data.lists[key] || []).map(row => {
      const entries = data.items[String(row.contract_id)] || [];
      const split = contract_split(entries, original_runs);
      const prepared = Object.assign({}, row, split, {
        entries,
        net_a_now: split.a_now - row.price - row.requested_cost,
        net_a_tom: split.a_tom - row.price - row.requested_cost,
        haystack: (row.contract_id + ' ' + (row.issuer_name || '') + ' ' + (row.first_item || '') + ' ' + entries.map(e => e.name).join(' ')).toLowerCase()
      });
      if (!all.has(row.contract_id)) all.set(row.contract_id, prepared);
      return prepared;
    });
    contract_rows.set(key, rows);
    const option = h('option', LIST_NAMES[key] + ' (' + rows.length + ')', '', c_list);
    option.value = key;
  }
  contract_rows.set('all', [...all.values()]);
  const option = h('option', 'Все без повторов (' + all.size + ')', '', c_list);
  option.value = 'all';
  c_list.value = contract_rows.get('auction_profit_now').length ? 'auction_profit_now' : 'all';
  selected_contract = null;
  c_kind.value = 'contracts';
  refresh_kind();
  paint_detail(null);
}
 
function net_of(row, list) {
  if (list.endsWith('_now')) return row.net_now;
  if (list.endsWith('_tomorrow')) return row.net_tomorrow;
  return Math.max(row.net_now, row.net_tomorrow);
}
 
function search_terms() {
  return c_search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
}
 
let list_widths = [100, 70, 300, 150, 90, 80, 110, 110, 110, 110, 130];
let detail_widths = [260, 110, 56, 84, 64, 130, 130];
 
const fitters = new Set();
 
function refit_tables() {
  for (const fit of fitters) fit();
}
 
function sort_arrow(sort, index) {
  return sort && sort.index === index ? (sort.dir > 0 ? ' ▲' : ' ▼') : '';
}
 
function compare_values(a, b) {
  if (a === b) return 0;
  if (typeof a === 'number' && typeof b === 'number') return a < b ? -1 : 1;
  return String(a).localeCompare(String(b));
}
 
function next_sort(sort, index, numeric) {
  if (sort && sort.index === index) return { index, dir: -sort.dir };
  return { index, dir: numeric ? -1 : 1 };
}
 
const LIST_COLUMNS = [
  ['Клон', '', row => ({ alpha: 0, hybrid: 1, omega: 2, none: 3 })[row.kind]],
  ['Тип', '', row => row.type],
  ['Первый предмет', '', row => (row.first_item || '').toLowerCase()],
  ['Продавец', '', row => (row.issuer_name || '').toLowerCase()],
  ['Цена', 'n', row => row.price],
  ['Запрос', 'n', row => row.requested_cost],
  ['Чистая сейчас', 'n', row => row.net_now],
  ['Чистая завтра', 'n', row => row.net_tomorrow],
  ['Чистая α сейчас', 'n', row => row.a_count ? row.net_a_now : -Infinity],
  ['Чистая α завтра', 'n', row => row.a_count ? row.net_a_tom : -Infinity],
  ['Выпущен', '', row => String(row.date_issued || '')]
];
 
const DETAIL_COLUMNS = [
  ['Предмет', '', entry => entry.name.toLowerCase()],
  ['Клон · схема', '', entry => blueprint_alpha.has(entry.type_id) ? (blueprint_alpha.get(entry.type_id) ? 0 : 1) : 2],
  ['Кол-во', 'n', entry => entry.quantity],
  ['Прогоны', 'n', entry => entry.profit_now === undefined && !blueprint_product.has(entry.type_id) ? 0 : entry.is_copy ? Math.max(entry.runs, 1) : (contracts_data.original_runs || 5)],
  ['Статус', '', entry => entry.is_included ? 0 : 1],
  ['За прогон сейчас', 'n', entry => entry.profit_now === undefined ? -Infinity : entry.profit_now],
  ['За прогон завтра', 'n', entry => entry.profit_tomorrow === undefined ? -Infinity : entry.profit_tomorrow]
];
 
let list_sort = null;
let detail_sort = null;
let detail_row = null;
 
function resizable(table, widths, parent_scroll) {
  const group = h('colgroup', null, '', table);
  const cols = widths.map(width => {
    const col = h('col', null, '', group);
    col.style.width = width + 'px';
    return col;
  });
  const container = table.parentElement;
  const fit = () => {
    if (!table.isConnected) {
      fitters.delete(fit);
      return;
    }
    const style = getComputedStyle(container);
    const available = container.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
    table.style.width = Math.max(widths.reduce((sum, width) => sum + width, 0), available) + 'px';
  };
  fitters.add(fit);
  fit();
  const cells = table.querySelectorAll('thead th');
  cells.forEach((cell, index) => {
    const grip = h('div', null, 'rz', cell);
    grip.addEventListener('mousedown', event => {
      event.preventDefault();
      event.stopPropagation();
      const start_x = event.clientX;
      const start_w = widths[index];
      const move = e => {
        widths[index] = Math.max(30, start_w + e.clientX - start_x);
        cols[index].style.width = widths[index] + 'px';
        fit();
      };
      const up = () => {
        window.removeEventListener('mousemove', move);
        window.removeEventListener('mouseup', up);
      };
      window.addEventListener('mousemove', move);
      window.addEventListener('mouseup', up);
    });
    grip.addEventListener('click', event => event.stopPropagation());
  });
}
 
function paint_contracts() {
  c_table.textContent = '';
  if (!contracts_data) return;
  const list = c_list.value;
  const terms = search_terms();
  let rows = contract_rows.get(list).filter(row => terms.every(term => row.haystack.includes(term)));
  const clone = c_clone.value;
  if (clone === 'alpha') rows = rows.filter(row => row.kind === 'alpha');
  else if (clone === 'usable') rows = rows.filter(row => row.kind === 'alpha' || row.kind === 'hybrid');
  else if (clone === 'omega') rows = rows.filter(row => row.kind === 'omega');
  if (c_exact.checked) rows = rows.filter(row => !row.is_inaccurate);
  const sort = c_sort.value;
  rows = rows.slice().sort((a, b) => {
    if (list_sort) return compare_values(LIST_COLUMNS[list_sort.index][2](a), LIST_COLUMNS[list_sort.index][2](b)) * list_sort.dir;
    if (sort === 'price') return a.price - b.price;
    if (sort === 'date') return String(b.date_issued).localeCompare(String(a.date_issued));
    if (sort === 'alpha') return (a.is_inaccurate ? 1 : 0) - (b.is_inaccurate ? 1 : 0) || Math.max(b.net_a_now, b.net_a_tom) - Math.max(a.net_a_now, a.net_a_tom);
    return (a.is_inaccurate ? 1 : 0) - (b.is_inaccurate ? 1 : 0) || net_of(b, list) - net_of(a, list);
  });
  const total = contract_rows.get(list).length;
  const limit = 500;
  const stamp_text = contracts_data.created_at ? ' · файл от ' + new Date(contracts_data.created_at * 1000).toLocaleString('ru-RU') : '';
  c_count.textContent = 'показано ' + Math.min(rows.length, limit) + ' из ' + rows.length + ' (всего ' + total + ')' + stamp_text;
 
  const table = h('table', null, '', c_table);
  const head = h('tr', null, '', h('thead', null, '', table));
  LIST_COLUMNS.forEach(([title, cls], index) => {
    const th = h('th', title + sort_arrow(list_sort, index), cls + ' sortable', head);
    th.addEventListener('click', () => {
      list_sort = next_sort(list_sort, index, cls === 'n');
      paint_contracts();
    });
  });
  const body = h('tbody', null, '', table);
  for (const row of rows.slice(0, limit)) {
    const tr = h('tr', null, 'row' + (row.contract_id === selected_contract ? ' sel' : ''), body);
    const mark = h('td', null, '', tr);
    clone_tag(row.kind, mark);
    if (row.is_inaccurate) h('span', '~', 'tag warn', mark);
    h('td', TYPE_NAMES[row.type] || row.type, '', tr);
    const first = h('td', row.first_item || '', '', tr);
    first.title = row.first_item || '';
    h('td', row.issuer_name || '', '', tr);
    h('td', money(row.price), 'n', tr);
    h('td', row.requested_cost > 0 ? money(row.requested_cost) : '', 'n', tr);
    signed(row.net_now, tr);
    signed(row.net_tomorrow, tr);
    if (row.a_count) {
      signed(row.net_a_now, tr);
      signed(row.net_a_tom, tr);
    } else {
      h('td', '', 'n', tr);
      h('td', '', 'n', tr);
    }
    h('td', String(row.date_issued || '').slice(0, 16).replace('T', ' '), '', tr);
    tr.addEventListener('click', () => {
      selected_contract = row.contract_id;
      paint_contracts();
      paint_detail(row);
    });
  }
  resizable(table, list_widths);
}
 
function open_schema(id) {
  show_tab(false);
  choose(id);
}
 
function paint_detail(row) {
  detail_row = row;
  c_detail.textContent = '';
  if (!row) {
    h('div', 'Выберите контракт в списке', '', c_detail).style.color = '#6b7785';
    return;
  }
  h('h3', 'Контракт ' + row.contract_id + ' · ' + (TYPE_NAMES[row.type] || row.type), '', c_detail);
  const kv = h('div', null, 'kv', c_detail);
  const add = (label, value, cls) => {
    h('span', label, '', kv);
    return h('span', value, cls || '', kv);
  };
  const money_signed = value => (value > 0 ? '+' : value < 0 ? '−' : '') + money(Math.abs(value));
  const sign_class = value => value > 0 ? 'pos' : value < 0 ? 'neg' : '';
  add('Продавец', row.issuer_name || String(row.issuer_id));
  add('Цена', money(row.price) + (row.start_price !== undefined ? ' (старт ' + money(row.start_price) + ')' : ''));
  add('Запрос предметов', row.requested_cost > 0 ? money(row.requested_cost) : 'нет');
  add('Выручка сейчас', money(row.profit_now));
  add('Выручка завтра', money(row.profit_tomorrow));
  add('Чистая сейчас', money_signed(row.net_now), sign_class(row.net_now));
  add('Чистая завтра', money_signed(row.net_tomorrow), sign_class(row.net_tomorrow));
  add('Выпущен', String(row.date_issued || '').slice(0, 16).replace('T', ' '));
  if (row.is_inaccurate) add('Точность', 'неточная оценка: нет цен материалов или запрошенный предмет нельзя оценить');
  if (ALPHA_KNOWN && row.kind !== 'none') {
    const kind_text = row.kind === 'alpha' ? 'α: все прибыльные чертежи доступны альфе' : row.kind === 'omega' ? 'Ω: все прибыльные чертежи только для омеги' : 'α+Ω: гибридный контракт';
    const kind_cell = add('Клон', '');
    clone_tag(row.kind, kind_cell);
    kind_cell.appendChild(document.createTextNode(' ' + kind_text));
    if (row.kind === 'hybrid') {
      add('Выручка α сейчас / завтра', money(row.a_now) + ' / ' + money(row.a_tom) + ' (' + row.a_count + ' чертежей)');
      add('Выручка Ω сейчас / завтра', money(row.o_now) + ' / ' + money(row.o_tom) + ' (' + row.o_count + ' чертежей)');
      add('Чистая α сейчас', money_signed(row.net_a_now), sign_class(row.net_a_now));
      add('Чистая α завтра', money_signed(row.net_a_tom), sign_class(row.net_a_tom));
    }
  }
 
  const terms = search_terms();
  const table = h('table', null, '', c_detail);
  const head = h('tr', null, '', h('thead', null, '', table));
  DETAIL_COLUMNS.forEach(([title, cls], index) => {
    const th = h('th', title + sort_arrow(detail_sort, index), cls + ' sortable', head);
    th.addEventListener('click', () => {
      detail_sort = next_sort(detail_sort, index, cls === 'n');
      paint_detail(detail_row);
    });
  });
  const body = h('tbody', null, '', table);
  const entries = detail_sort
    ? row.entries.slice().sort((a, b) => compare_values(DETAIL_COLUMNS[detail_sort.index][2](a), DETAIL_COLUMNS[detail_sort.index][2](b)) * detail_sort.dir)
    : row.entries;
  for (const item of entries) {
    const hit = terms.length && terms.some(term => item.name.toLowerCase().includes(term));
    const tr = h('tr', null, hit ? 'hit' : '', body);
    const name = h('td', null, 'wrap', tr);
    const link = h('span', item.name, 'link', name);
    link.addEventListener('click', () => {
      c_search.value = item.name;
      paint_contracts();
      paint_detail(row);
    });
    const action = h('td', null, '', tr);
    const target = blueprint_product.has(item.type_id) ? blueprint_product.get(item.type_id) : items.has(item.type_id) ? item.type_id : null;
    if (target !== null) {
      if (ALPHA_KNOWN && blueprint_alpha.has(item.type_id)) h('span', blueprint_alpha.get(item.type_id) ? 'α' : 'Ω', 'tag ' + (blueprint_alpha.get(item.type_id) ? 'alpha' : 'omega'), action).style.marginRight = '6px';
      const open = h('span', 'схема', 'link', action);
      open.addEventListener('click', () => open_schema(target));
    }
    h('td', String(item.quantity), 'n', tr);
    const is_blueprint = blueprint_product.has(item.type_id) || item.profit_now !== undefined;
    h('td', !is_blueprint ? '' : item.is_copy ? String(Math.max(item.runs, 1)) : 'ориг. ×' + (contracts_data.original_runs || 5), 'n', tr);
    h('td', item.is_included ? '' : 'запрос', '', tr).style.color = '#92400e';
    if (item.profit_now !== undefined) {
      signed(item.profit_now, tr);
      signed(item.profit_tomorrow, tr);
    } else {
      h('td', '', '', tr);
      h('td', '', '', tr);
    }
  }
  resizable(table, detail_widths);
}
 
const ITEM_COLUMNS = [
  ['№', 'n', row => row.line],
  ['Клон', '', row => row.is_alpha ? 0 : 1],
  ['Предмет', '', row => row.name.toLowerCase()],
  ['Схема', '', row => blueprint_product.has(row.id) ? 0 : 1],
  ['Кол-во', 'n', row => row.quantity],
  ['Тип', '', row => row.is_original ? 0 : 1],
  ['Прогоны', 'n', row => row.runs],
  ['ME', 'n', row => row.material_efficiency],
  ['TE', 'n', row => row.time_efficiency],
  ['Прибыль сейчас', 'n', row => row.profit_now],
  ['Прибыль завтра', 'n', row => row.profit_tomorrow],
  ['За прогон сейчас', 'n', row => row.profit_now_per_run],
  ['За прогон завтра', 'n', row => row.profit_tomorrow_per_run]
];
let item_widths = [50, 80, 280, 110, 70, 80, 70, 44, 44, 120, 120, 120, 120];
 
function load_items(data) {
  items_data = data;
  item_rows = data.items.map(row => Object.assign({}, row, { haystack: (row.name + ' ' + row.line).toLowerCase() }));
  selected_item = null;
  item_sort = null;
  c_kind.value = 'items';
  refresh_kind();
}
 
function paint_items() {
  i_table.textContent = '';
  if (!items_data) return;
  const terms = search_terms();
  let rows = item_rows.filter(row => terms.every(term => row.haystack.includes(term)));
  const clone = c_clone.value;
  if (clone === 'alpha' || clone === 'usable') rows = rows.filter(row => row.is_alpha);
  else if (clone === 'omega') rows = rows.filter(row => !row.is_alpha);
  if (c_exact.checked) rows = rows.filter(row => !row.is_inaccurate);
  if (item_sort) rows = rows.slice().sort((a, b) => compare_values(ITEM_COLUMNS[item_sort.index][2](a), ITEM_COLUMNS[item_sort.index][2](b)) * item_sort.dir);
  c_count.textContent = 'показано ' + Math.min(rows.length, 2000) + ' из ' + item_rows.length;
  const table = h('table', null, '', i_table);
  const head = h('tr', null, '', h('thead', null, '', table));
  ITEM_COLUMNS.forEach(([title, cls], index) => {
    const th = h('th', title + sort_arrow(item_sort, index), cls + ' sortable', head);
    th.addEventListener('click', () => {
      item_sort = next_sort(item_sort, index, cls === 'n');
      paint_items();
    });
  });
  const body = h('tbody', null, '', table);
  for (const row of rows.slice(0, 2000)) {
    const tr = h('tr', null, 'row' + (row.line === selected_item ? ' sel' : ''), body);
    h('td', String(row.line), 'n', tr);
    const mark = h('td', null, '', tr);
    h('span', row.is_alpha ? 'α' : 'Ω', 'tag ' + (row.is_alpha ? 'alpha' : 'omega'), mark);
    if (row.is_inaccurate) h('span', '~', 'tag warn', mark);
    h('td', null, 'wrap', tr).appendChild(h('span', row.name, ''));
    const action = h('td', null, '', tr);
    if (blueprint_product.has(row.id)) {
      const open = h('span', 'схема', 'link', action);
      open.addEventListener('click', event => {
        event.stopPropagation();
        open_schema(blueprint_product.get(row.id));
      });
    }
    h('td', String(row.quantity), 'n', tr);
    h('td', row.is_original ? 'оригинал' : 'копия', '', tr);
    h('td', String(row.runs), 'n', tr);
    h('td', String(row.material_efficiency), 'n', tr);
    h('td', String(row.time_efficiency), 'n', tr);
    signed(row.profit_now, tr);
    signed(row.profit_tomorrow, tr);
    signed(row.profit_now_per_run, tr);
    signed(row.profit_tomorrow_per_run, tr);
    tr.addEventListener('click', () => {
      selected_item = row.line;
      paint_items();
      paint_item_side(row);
    });
  }
  resizable(table, item_widths);
  if (!i_side.firstChild) paint_item_side(null);
}
 
function paint_item_side(row) {
  i_side.textContent = '';
  const totals = items_data.totals || {};
  h('h3', 'Итого по файлу', '', i_side);
  const kv = h('div', null, 'kv', i_side);
  const add = (label, value, cls) => {
    h('span', label, '', kv);
    return h('span', value, cls || '', kv);
  };
  add('Предметов', String(totals.items_count));
  add('Доступно альфе', String(totals.alpha_count));
  add('Не распознано', String(totals.unmatched_count));
  add('Неточных', String(totals.inaccurate_count));
  add('Прибыль всех сейчас / завтра', money(totals.all_profit_now) + ' / ' + money(totals.all_profit_tomorrow));
  add('Прибыль α сейчас / завтра', money(totals.alpha_profit_now) + ' / ' + money(totals.alpha_profit_tomorrow));
  if (row) {
    h('h3', row.name, '', i_side);
    const info = h('div', null, 'kv', i_side);
    const put = (label, value, cls) => {
      h('span', label, '', info);
      return h('span', value, cls || '', info);
    };
    const money_signed = value => (value > 0 ? '+' : value < 0 ? '−' : '') + money(Math.abs(value));
    const sign_class = value => value > 0 ? 'pos' : value < 0 ? 'neg' : '';
    put('Строка', String(row.line));
    put('Количество', String(row.quantity));
    put('Тип', (row.is_original ? 'оригинал' : 'копия') + ', прогонов ' + row.runs);
    put('ME / TE', row.material_efficiency + ' / ' + row.time_efficiency);
    const clone_cell = put('Клон', '');
    h('span', row.is_alpha ? 'α' : 'Ω', 'tag ' + (row.is_alpha ? 'alpha' : 'omega'), clone_cell);
    clone_cell.appendChild(document.createTextNode(row.is_alpha ? ' доступен альфе' : ' только омега'));
    if (row.is_inaccurate) put('Точность', 'неточная оценка: у материалов нет цены');
    put('Прибыль сейчас', money_signed(row.profit_now), sign_class(row.profit_now));
    put('Прибыль завтра', money_signed(row.profit_tomorrow), sign_class(row.profit_tomorrow));
    put('За прогон сейчас', money_signed(row.profit_now_per_run), sign_class(row.profit_now_per_run));
    put('За прогон завтра', money_signed(row.profit_tomorrow_per_run), sign_class(row.profit_tomorrow_per_run));
    if (blueprint_product.has(row.id)) {
      const open = h('button', 'Открыть схему производства', '', i_side);
      open.addEventListener('click', () => open_schema(blueprint_product.get(row.id)));
    }
  }
  const bad = items_data.unmatched || [];
  if (bad.length) {
    const details = h('details', null, '', i_side);
    h('summary', 'Не распознано (' + bad.length + ')', '', details);
    for (const entry of bad) h('div', 'Строка ' + entry.line + ': ' + entry.text + ' — ' + entry.reason, 'bad', details);
  }
}
 
function refresh_kind() {
  const kind = c_kind.value;
  const loaded = kind === 'contracts' ? contracts_data : items_data;
  c_list.style.display = kind === 'contracts' ? '' : 'none';
  c_sort.style.display = kind === 'contracts' ? '' : 'none';
  c_body.style.display = kind === 'contracts' && contracts_data ? 'flex' : 'none';
  i_body.style.display = kind === 'items' && items_data ? 'flex' : 'none';
  c_empty.style.display = loaded ? 'none' : '';
  c_empty.textContent = kind === 'contracts'
    ? 'Перетащите сюда файл contracts_view.json из Data/Debug (результат режима 1) или нажмите «Файл…»'
    : 'Перетащите сюда файл items_analysis.json из Data/Debug (результат режима 2) или нажмите «Файл…»';
  if (!loaded) {
    c_count.textContent = '';
    return;
  }
  if (kind === 'contracts') paint_contracts();
  else paint_items();
  if (kind === 'items' && !selected_item) paint_item_side(null);
}
 
function paint_current() {
  if (c_kind.value === 'contracts') paint_contracts();
  else paint_items();
}
 
function show_tab(contracts) {
  contracts_panel.classList.toggle('on', contracts);
  tab_button.textContent = contracts ? 'Схема' : 'Анализ';
}
 
function read_file(file) {
  const reader = new FileReader();
  reader.onload = () => {
    let data = null;
    try {
      data = JSON.parse(reader.result);
    } catch (error) {
      data = null;
    }
    if (data && data.lists && data.items) {
      load_contracts(data);
    } else if (data && Array.isArray(data.items) && data.totals) {
      load_items(data);
    } else {
      c_body.style.display = 'none';
      i_body.style.display = 'none';
      c_empty.style.display = '';
      c_empty.textContent = 'Не удалось прочитать файл «' + file.name + '»: нужен contracts_view.json (режим 1) или items_analysis.json (режим 2)';
      c_count.textContent = '';
    }
    show_tab(true);
  };
  reader.readAsText(file);
}
 
tab_button.addEventListener('click', () => show_tab(!contracts_panel.classList.contains('on')));
document.getElementById('open').addEventListener('click', () => document.getElementById('file').click());
document.getElementById('file').addEventListener('change', event => {
  if (event.target.files.length) read_file(event.target.files[0]);
  event.target.value = '';
});
for (const control of [c_list, c_clone, c_exact]) control.addEventListener('change', paint_current);
c_kind.addEventListener('change', refresh_kind);
c_sort.addEventListener('change', () => {
  list_sort = null;
  paint_contracts();
});
c_search.addEventListener('input', () => {
  if (c_kind.value === 'items') {
    paint_items();
    return;
  }
  paint_contracts();
  if (selected_contract !== null) {
    const row = contract_rows.get(c_list.value).find(r => r.contract_id === selected_contract);
    if (row) paint_detail(row);
  }
});
function bind_split(bar, panel) {
  bar.addEventListener('mousedown', event => {
    event.preventDefault();
    bar.classList.add('drag');
    const move = e => {
      panel.style.width = Math.max(280, Math.min(window.innerWidth - 340, window.innerWidth - e.clientX - 4)) + 'px';
      refit_tables();
    };
    const up = () => {
      bar.classList.remove('drag');
      window.removeEventListener('mousemove', move);
      window.removeEventListener('mouseup', up);
    };
    window.addEventListener('mousemove', move);
    window.addEventListener('mouseup', up);
  });
}
bind_split(document.getElementById('c_split'), c_detail);
bind_split(document.getElementById('i_split'), i_side);
const drop = document.getElementById('drop');
let drag_depth = 0;
window.addEventListener('dragenter', event => {
  event.preventDefault();
  drag_depth++;
  drop.classList.add('on');
});
window.addEventListener('dragover', event => event.preventDefault());
window.addEventListener('dragleave', () => {
  drag_depth = Math.max(0, drag_depth - 1);
  if (!drag_depth) drop.classList.remove('on');
});
window.addEventListener('drop', event => {
  event.preventDefault();
  drag_depth = 0;
  drop.classList.remove('on');
  if (event.dataTransfer && event.dataTransfer.files.length) read_file(event.dataTransfer.files[0]);
});
 
paint_legend();
const start = parseInt(location.hash.slice(1), 10);
if (items.has(start)) select(start, false);
</script>
</body>
</html>
""";

    private static void Write_debug(string file_name, JsonNode data)
    {
        Directory.CreateDirectory(Debug_dir);
        File.WriteAllText(Path.Combine(Debug_dir, file_name), data.ToJsonString(Json_options));
    }
}