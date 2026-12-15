using System.Text;

namespace Sezika.RepositoryTrainer;

internal static class BankTransfer
{
    private const string Dataset = "PolyAI-LDN/task-specific-datasets";
    private const string Revision = "57ec275d8078af65b7731c2a98be812d844a6d6b";
    private const string Train = "banking_data/train.csv";
    private const string TrainHash = "b06e26ac675513959a63135f11b94ea7786ed02da65db93a5650d8838cbc664b";
    private static readonly TrainingCandidate[] Intents =
    [
        new("card_arrival", "Check when a new card will arrive"),
        new("activate_my_card", "Activate a card"),
        new("cancel_transfer", "Cancel a money transfer"),
        new("transaction_charged_twice", "Report being charged twice for one transaction"),
        new("wrong_amount_of_cash_received", "Report receiving the wrong amount of cash from an ATM"),
        new("card_payment_not_recognised", "Report an unrecognized card payment")
    ];
    private sealed record Example(int Row, string Hash, string Text, string Family, string Label);

    internal static async Task<TrainingRow[]> CollectAsync(string freshRoot, RunBudget budget, string? archive=null)
    {
        budget.Check();
        var probe = Parse("text,category\r\n\"One, \"\"two\"\"\nthree\",card_arrival\r\n", 1, budget).Single();
        if (probe.Text != "One, \"two\"\nthree" || probe.Label != "card_arrival")
            throw new InvalidDataException("Banking CSV probe failed.");
        var root = Data.Within(freshRoot, "banking");
        if (!Directory.Exists(freshRoot) || Directory.Exists(root)) throw new IOException("Fresh banking root required.");
        Directory.CreateDirectory(root);
        using var assets = new StreamWriter(new FileStream(Data.Within(root,"assets.tsv"),FileMode.CreateNew));
        assets.WriteLine("url\tbytes\tsha256\tlicense");
        async Task<byte[]> Fetch(string path, int bytes, string hash)
        {
            var url = "https://raw.githubusercontent.com/" + Dataset + "/" + Revision + "/" + path;
            if(archive!=null)
            {
                var original=Data.Within(archive,path);
                if(new FileInfo(original).Length!=bytes || Data.FileHash(original,budget)!=hash)
                    throw new InvalidDataException("Banking archived bytes differ.");
                var destination=Data.Within(root,path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Assets.CopyNew(original,destination,budget);
                if(Data.FileHash(destination,budget)!=hash)throw new IOException("Readback differs.");
                assets.WriteLine($"{url}\t{bytes}\t{hash}\tCC-BY-4.0");
                return await File.ReadAllBytesAsync(destination,budget.Token);
            }
            for (int attempt = 0; attempt < 2; attempt++)
            {
                budget.Check();
                using var handler = new HttpClientHandler
                {
                    AllowAutoRedirect = false, UseCookies = false, UseProxy = attempt != 0,
                    Proxy = attempt == 0 ? null : new System.Net.WebProxy("http://127.0.0.1:7890")
                };
                using var client = new HttpClient(handler)
                {
                    MaxResponseContentBufferSize = bytes, Timeout = TimeSpan.FromSeconds(25)
                };
                Console.WriteLine($"Banking {path} attempt={attempt+1}/2");
                byte[] data;
                try { data = await client.GetByteArrayAsync(url, budget.Token); }
                catch (Exception ex) when (attempt == 0 && !budget.Token.IsCancellationRequested &&
                    ex is HttpRequestException or TaskCanceledException)
                {
                    await Task.Delay(400, budget.Token);
                    continue;
                }
                if (data.Length != bytes || Data.Hash(data) != hash) throw new InvalidDataException("Banking asset changed.");
                var target = Data.Within(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using (var file = new FileStream(target, FileMode.CreateNew))
                    await file.WriteAsync(data, budget.Token);
                if (Data.FileHash(target,budget) != hash) throw new IOException("Banking readback differs.");
                assets.WriteLine($"{url}\t{bytes}\t{hash}\tCC-BY-4.0");
                return data;
            }
            throw new IOException("Banking attempt limit.");
        }
        await Fetch("LICENSE", 18650, "7e7170e3cebf88a9f60c7b8421418323c09304da1af4d5e90f4da1dc1c8a2661");
        await Fetch("README.md", 4735, "7b9ce9069931cc2de89dce8c7ffb53d07806cf413601ccf133b9af5227b3a373");
        var csv = await Fetch(Train, 839073, TrainHash);
        var rows = Parse(new UTF8Encoding(false,true).GetString(csv), 10003, budget);
        if (rows.Select(r => r.Label).Distinct(StringComparer.Ordinal).Count() != 77)
            throw new InvalidDataException("Banking category denominator differs.");
        var first = new Dictionary<string, Example>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            budget.Check();
            if (!first.TryAdd(row.Family,row) && first[row.Family].Label != row.Label) conflicts.Add(row.Family);
        }
        var groups = Intents.Select(intent => first.Values.Where(x => x.Label == intent.Id && !conflicts.Contains(x.Family))
            .OrderBy(x => x.Family, StringComparer.Ordinal).Take(24).ToArray()).ToArray();
        if (groups.Any(group => group.Length != 24)) throw new InvalidDataException("Incomplete banking class selection.");
        var selected = new Dictionary<int, string>();
        var result = new List<TrainingRow>(144);
        for (int round = 0; round < 24; round++)
        foreach (var group in groups)
        {
            budget.Check();
            var row = group[round];
            var split = round < 8 ? "train" : "development";
            var order = Intents.OrderBy(c => Data.Hash("bank-order-v1\n" + row.Hash + "\n" + c.Id), StringComparer.Ordinal).ToArray();
            var item = new TrainingRow("bank-" + row.Hash, row.Family, row.Family, split, "en",
                MarkerQuestionType.Choice, row.Text, "Which banking request best matches this message?",
                order, order.Select(c => c.Id == row.Label ? 1f : 0f).ToArray(), row.Hash, row.Row)
            {
                Source = new(Dataset, Revision, Train, TrainHash, "train", row.Row)
            };
            Corpus.Validate(item);
            selected.Add(row.Row, split);
            result.Add(item);
        }
        using var ledger = new StreamWriter(new FileStream(Data.Within(root,"derivation.tsv"),FileMode.CreateNew));
        ledger.WriteLine("row\trecord_sha256\tfamily\tcategory\tdecision");
        foreach (var row in rows)
        {
            budget.Check();
            var action = conflicts.Contains(row.Family) ? "conflict" :
                first[row.Family].Row != row.Row ? "duplicate" :
                !Intents.Any(c => c.Id == row.Label) ? "outside_six_classes" :
                selected.GetValueOrDefault(row.Row,"cap");
            ledger.WriteLine($"{row.Row}\t{row.Hash}\t{row.Family}\t{row.Label}\t{action}");
        }
        Console.WriteLine($"Banking rows={rows.Length},families={first.Count},conflicts={conflicts.Count},train=48,development=96");
        return result.ToArray();
    }

    internal static TrainingRow[] Panels(string archive, string freshRoot, RunBudget budget)
    {
        budget.Check();
        var previous = Data.Within(Directory.GetParent(Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive)))!.FullName, "rows.jsonl");
        var csv = Data.Within(archive,Train);
        const string oldHash = "2de6b5aca4b1402655e3c92bfe32585420d541b96937771b96605831dd69cbe5";
        const string licenseHash = "7e7170e3cebf88a9f60c7b8421418323c09304da1af4d5e90f4da1dc1c8a2661";
        const string readmeHash = "7b9ce9069931cc2de89dce8c7ffb53d07806cf413601ccf133b9af5227b3a373";
        if (new FileInfo(csv).Length != 839073 || Data.FileHash(csv,budget) != TrainHash ||
            Data.FileHash(Data.Within(archive,"LICENSE"),budget) != licenseHash ||
            Data.FileHash(Data.Within(archive,"README.md"),budget) != readmeHash ||
            Data.FileHash(previous,budget) != oldHash)
            throw new InvalidDataException("Panel inputs or previous six-class selection differ.");
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = File.OpenText(previous))
        {
            for (int i=0;i<144;i++)
            {
                budget.Check();
                var row = System.Text.Json.JsonSerializer.Deserialize(reader.ReadLine() ?? throw new InvalidDataException("Missing previous record."),TrainerJson.Default.TrainingRow);
                if (row?.Source?.FileSha256 != TrainHash || !reserved.Add(row.Family))
                    throw new InvalidDataException("Previous family or source differs.");
            }
            if (reader.ReadLine()!=null) throw new InvalidDataException("Previous denominator exceeds 144.");
        }
        var probe = Parse("text,category\r\n\"One, \"\"two\"\"\nthree\",card_arrival\r\n",1,budget).Single();
        if (probe.Text != "One, \"two\"\nthree") throw new InvalidDataException("Panel CSV probe failed.");
        var rows = Parse(File.ReadAllText(csv,new UTF8Encoding(false,true)),10003,budget);
        TrainingCandidate[] labels =
        [
            new("pending_card_payment","Card payment still pending"),
            new("declined_cash_withdrawal","ATM cash withdrawal declined"),
            new("transfer_fee_charged","Fee charged for a bank transfer"),
            new("card_payment_not_recognised","Unrecognized card payment"),
            new("pending_transfer","Bank transfer still pending"),
            new("card_payment_fee_charged","Fee charged for a card payment"),
            new("cash_withdrawal_not_recognised","Unrecognized ATM cash withdrawal"),
            new("declined_transfer","Bank transfer declined"),
            new("cash_withdrawal_charge","Fee charged for an ATM cash withdrawal"),
            new("declined_card_payment","Card payment declined"),
            new("direct_debit_payment_not_recognised","Unrecognized direct debit payment"),
            new("pending_cash_withdrawal","ATM cash withdrawal still pending")
        ];
        var first = new Dictionary<string,Example>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            budget.Check();
            if (!first.TryAdd(row.Family,row) && first[row.Family].Label != row.Label) conflicts.Add(row.Family);
        }
        if (!reserved.IsSubsetOf(first.Keys)) throw new InvalidDataException("Previous families missing in original source.");
        var used = new HashSet<string>(reserved,StringComparer.Ordinal);
        var slots = new Dictionary<int,(string Panel,TrainingRow Item)>();
        var output = new List<TrainingRow>(384);
        foreach (var seed in new[]{"dev","17","41","73"})
        {
            var block = new TrainingRow[96];
            for (var i=0;i<labels.Length;i++)
            {
                budget.Check();
                var picks = first.Values.Where(x=>x.Label==labels[i].Id && !used.Contains(x.Family) && !conflicts.Contains(x.Family))
                    .OrderBy(x=>Data.Hash("bank-panel-v1\n"+seed+"\n"+x.Family),StringComparer.Ordinal).Take(8).ToArray();
                if (picks.Length!=8) throw new InvalidDataException("Insufficient distinct banking families.");
                for(int j=0;j<8;j++)
                {
                    budget.Check();
                    var row=picks[j];
                    if (!used.Add(row.Family)) throw new InvalidDataException("Panel overlap.");
                    var order=labels.OrderBy(c=>Data.Hash("bank-order-v1\n"+row.Hash+"\n"+c.Id),StringComparer.Ordinal).ToArray();
                    var item=new TrainingRow("bank-"+row.Hash,row.Family,row.Family,seed=="dev"?"development":"train","en",
                        MarkerQuestionType.Choice,row.Text,"Which banking request best matches this message?",
                        order,order.Select(c=>c.Id==row.Label?1f:0f).ToArray(),row.Hash,row.Row)
                    { Source = new(Dataset,Revision,Train,TrainHash,"train",row.Row) };
                    Corpus.Validate(item);
                    block[12*j+i]=item;
                    slots.Add(row.Row,(seed,item));
                }
            }
            if (seed=="dev") foreach(var item in block) output.Add(item);
            else output.InsertRange(output.Count-96,block);
            Console.WriteLine($"Banking panel {seed} selected={block.Length},cumulative={slots.Count}");
        }
        var root = Data.Within(freshRoot,"banking");
        if (!Directory.Exists(freshRoot) || Directory.Exists(root)) throw new IOException("Fresh banking panel root required.");
        Directory.CreateDirectory(root);
        using var assets = new StreamWriter(new FileStream(Data.Within(root,"assets.tsv"),FileMode.CreateNew));
        assets.WriteLine("url\tsha256\tlicense");
        foreach(var (path,sha) in new[]{("LICENSE",licenseHash),("README.md",readmeHash),(Train,TrainHash)})
        {
            budget.Check();
            var dest=Data.Within(root,path);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            Assets.CopyNew(Data.Within(archive,path),dest,budget);
            if (Data.FileHash(dest,budget)!=sha) throw new IOException("Banking panel archive digest differs.");
            assets.WriteLine($"https://raw.githubusercontent.com/{Dataset}/{Revision}/{path}\t{sha}\tCC-BY-4.0");
        }
        using var ledger = new StreamWriter(new FileStream(Data.Within(root,"derivation.tsv"),FileMode.CreateNew));
        ledger.WriteLine("row\trecord_sha256\tfamily\tcategory\tdecision\tpanel");
        foreach (var row in rows)
        {
            budget.Check();
            var action = reserved.Contains(row.Family) ? "prior_family" :
                conflicts.Contains(row.Family) ? "conflict" : first[row.Family].Row!=row.Row ? "duplicate" :
                !labels.Any(x=>x.Id==row.Label) ? "outside_twelve_classes" :
                slots.TryGetValue(row.Row,out var selection) ? selection.Item.Split : "cap";
            ledger.WriteLine($"{row.Row}\t{row.Hash}\t{row.Family}\t{row.Label}\t{action}\t{slots.GetValueOrDefault(row.Row).Panel}");
        }
        return output.ToArray();
    }

    // This SHA-pinned CSV uses CRLF between records and bare LF inside quoted text.
    // The final category is always unquoted, so the final comma separates both fields.
    private static Example[] Parse(string csv, int expected, RunBudget budget)
    {
        if (expected is < 1 or > 10003 || csv.Length > 839073) throw new InvalidDataException("Banking input bound.");
        var records = csv.Split("\r\n", expected + 2, StringSplitOptions.None);
        if (records.Length != expected + 2 || records[0] != "text,category" || records[^1] != "")
            throw new InvalidDataException("Banking CSV record boundaries differ.");
        var result = new Example[expected];
        for (int i = 1; i <= expected; i++)
        {
            budget.Check();
            var raw = records[i];
            int index = raw.LastIndexOf(',');
            if (index < 1 || index > 16384 || index + 1 >= raw.Length) throw new InvalidDataException("Banking fields differ.");
            var label = raw[(index+1)..];
            var text = raw[..index];
            if (text.StartsWith('"') && text.EndsWith('"') && text.Length >= 2)
                text = text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            else if (text.Contains(',') || text.Contains('\n') || text.Contains('"'))
                throw new InvalidDataException("Banking unquoted field invalid.");
            var key = new string(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
            if (key.Length == 0 || (label != "reverted_card_payment?" && label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
                throw new InvalidDataException("Banking text or label missing.");
            result[i-1] = new(i,Data.Hash(raw),text,Data.Hash("bank-family-v1\n" + key),label);
            if (i % 2000 == 0) Console.WriteLine($"Banking records={i}/{expected}");
        }
        return result;
    }
}
