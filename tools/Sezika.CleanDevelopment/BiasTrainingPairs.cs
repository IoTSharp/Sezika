using Sezika;

namespace Sezika.RepositoryTrainer;

// Authored training examples only. Fixed short templates cannot establish semantic generalization.
// Each adjacent pair keeps its prompt and changes the fact that determines the answer.
internal static class BiasTrainingPairs
{
    internal const string Dataset = "sezika/semantic-pairs-v1";
    private const int PairCount = 32;
    private sealed record Pair(string Topic, string Language, string Question, string Yes, string No);

    private static readonly Pair[] Examples =
    [
        new("pigment", "zh", "陶罐上的花纹是蓝色的吗？",
            "陶罐的底色是白色，花纹是蓝色。", "陶罐的底色是蓝色，花纹是白色。"),
        new("music", "en", "Does Maya play the cello in this duet?",
            "Maya plays cello and Theo plays flute in the duet.", "Theo plays cello and Maya plays flute in the duet."),
        new("habitat", "zh", "海獭住在南岛吗？",
            "海獭住在南岛，海豹住在北岛。", "海獭住在北岛，海豹住在南岛。"),
        new("weaving", "en", "Is the scarf made of wool?",
            "The scarf is woven from wool and the shawl from silk.", "The scarf is woven from silk and the shawl from wool."),
        new("direction", "zh", "古塔在山谷的西边吗？",
            "山谷位于古塔的东边。", "山谷位于古塔的西边。"),
        new("furniture", "en", "Is the rug under the table?",
            "The table is directly above the rug.", "The table is beside the rug."),
        new("recipe", "zh", "这份面包配方用到了燕麦吗？",
            "这份面包的全部原料是面粉、燕麦和水。", "这份面包的全部原料是面粉、芝麻和水。"),
        new("festival", "en", "Is a puppet show part of this festival?",
            "The entire festival program consists of a puppet show and a dance.", "The entire festival program consists of a concert and a dance."),
        new("parcel", "zh", "这件包裹是小芸寄出的吗？",
            "小芸把这件包裹寄给了小文。", "小文把这件包裹寄给了小芸。"),
        new("portrait", "en", "Did Iris paint the portrait?",
            "Iris painted a portrait of Noor.", "Noor painted a portrait of Iris."),
        new("poetry", "zh", "这首诗的原文是中文吗？",
            "诗人把这首诗从中文译成了法文。", "诗人把这首诗从法文译成了中文。"),
        new("sculpture", "en", "Was the statue carved from marble?",
            "The statue was carved from marble to resemble wood.", "The statue was carved from wood to resemble marble."),
        new("suitcase", "zh", "这张地图在行李箱里吗？",
            "这张地图放在一个文件袋里，文件袋在行李箱内。", "这张地图放在一个文件袋里，文件袋在行李箱外。"),
        new("pottery", "en", "Is the teacup inside the crate?",
            "The teacup is inside a box packed inside the crate.", "The teacup is inside a box sitting next to the crate."),
        new("orchard", "zh", "按照果园的标记，这棵树是梨树吗？",
            "果园里圆牌代表梨树，方牌代表枣树。这棵树挂着圆牌。", "果园里圆牌代表梨树，方牌代表枣树。这棵树挂着方牌。"),
        new("cartography", "en", "Does the symbol at Pine Hill mark a spring?",
            "On this map a dot denotes a spring and a star denotes a cave. Pine Hill has a dot.", "On this map a dot denotes a spring and a star denotes a cave. Pine Hill has a star."),
        new("tennis", "zh", "这场网球赛的胜者是小周吗？",
            "在这场网球赛中，小陈输给了小周。", "在这场网球赛中，小周输给了小陈。"),
        new("election", "en", "Was Jules elected club captain?",
            "Jules defeated Pat in the election for club captain.", "Pat defeated Jules in the election for club captain."),
        new("planter", "zh", "换盆后罗勒种在木盆里吗？",
            "园丁把罗勒从陶盆移栽到了木盆。", "园丁把罗勒从木盆移栽到了陶盆。"),
        new("costume", "en", "Is the actor wearing a cape now?",
            "The actor just replaced a coat with a cape.", "The actor just replaced a cape with a coat."),
        new("astronomy", "zh", "在这个星系模型中，紫星绕橙星运转吗？",
            "模型中橙星固定，紫星围绕橙星运转。", "模型中紫星固定，橙星围绕紫星运转。"),
        new("dance", "en", "Does Hana lead this dance?",
            "Sol follows Hana in this dance.", "Hana follows Sol in this dance."),
        new("jigsaw", "zh", "红色和黄色拼图有公共边吗？",
            "三片正方形拼图紧挨着排成一行，从左到右是红、黄、绿。", "三片正方形拼图紧挨着排成一行，从左到右是红、绿、黄。"),
        new("mosaic", "en", "Are the two tiles the same shape?",
            "The gold tile is a hexagon and the silver tile is a hexagon.", "The gold tile is a hexagon and the silver tile is a triangle."),
        new("photography", "zh", "这张照片拍到的是镜中倒影吗？",
            "相机对准镜面，拍下了花瓶在镜中的影像。", "相机对准实物，直接拍下了花瓶本身。"),
        new("radio", "en", "Is the speaker in the studio?",
            "The speaker is in the studio while the producer is at home.", "The producer is in the studio while the speaker is at home."),
        new("meteorology", "zh", "这阵风是从海面吹来的吗？",
            "这阵风从海面吹向沙滩。", "这阵风从沙滩吹向海面。"),
        new("river", "en", "Is Brookford upstream of Milltown?",
            "The river flows from Brookford to Milltown.", "The river flows from Milltown to Brookford."),
        new("woodwork", "zh", "师傅用松木做的是椅子吗？",
            "师傅用松木做椅子，用榆木做凳子。", "师傅用榆木做椅子，用松木做凳子。"),
        new("bakery", "en", "Does the tart contain pears?",
            "The tart contains only pears and pastry.", "The tart contains only peaches and pastry."),
        new("lettering", "zh", "这块牌子最左侧的字是春吗？",
            "牌子上从左到右写着春、夏、秋、冬。", "牌子上从左到右写着冬、秋、夏、春。"),
        new("necklace", "en", "Is the green bead between the two white beads?",
            "Three beads lie in a straight line in this order: white, green, white.", "Three beads lie in a straight line in this order: white, white, green.")
    ];

    internal static TrainingRow[] Build(TrainingRow[] frozen, RunBudget budget)
    {
        budget.Check();
        if (frozen.Length != BiasRows.Maximum)
            throw new InvalidDataException("Pair isolation requires the complete v5 package.");
        var rows = Generate(PairCount, budget);
        Isolate(rows, frozen, budget);
        Console.WriteLine($"Training pairs={PairCount} rows={rows.Length} sha={rows[0].Source!.FileSha256}");
        return rows;
    }

    private static TrainingRow[] Generate(int count, RunBudget budget)
    {
        budget.Check();
        if (count is < 1 or > PairCount || Examples.Length != PairCount)
            throw new InvalidDataException("Unexpected training pair denominator.");
        // Canonical in-memory source: UTF-8 TSV, LF after every row. Its digest is independent
        // of the source file's line endings. Neither topic nor target is part of encoder input.
        var lines = new string[count * 2];
        for (int i = 0; i < count; i++)
        {
            budget.Check();
            var p = Examples[i];
            if (p.Language != ((i & 1) == 0 ? "zh" : "en") || BiasRows.StateKey(p.Yes) == BiasRows.StateKey(p.No))
                throw new InvalidDataException("Unexpected language or identical contrast states.");
            lines[2 * i] = $"{p.Topic}\t{p.Language}\t{p.Yes}\t{p.Question}\t1";
            lines[2 * i + 1] = $"{p.Topic}\t{p.Language}\t{p.No}\t{p.Question}\t0";
        }
        var digest = Data.Hash(string.Join("\n", lines) + "\n");
        var rows = new TrainingRow[lines.Length];
        for (int i = 0; i < rows.Length; i++)
        {
            budget.Check();
            var p = Examples[i / 2];
            bool yes = (i & 1) == 0, zh = p.Language == "zh";
            string state = yes ? p.Yes : p.No;
            rows[i] = new TrainingRow(Data.Hash(Dataset + "\n" + lines[i]), Data.Hash(Dataset + "\n" + p.Topic),
                BiasRows.StateKey(state), "train", p.Language, MarkerQuestionType.Boolean, state, p.Question,
                [new("false", zh ? "否" : "No"), new("true", zh ? "是" : "Yes")],
                yes ? [0f, 1f] : [1f, 0f], Data.Hash(lines[i]), i + 1)
            {
                Source = new(Dataset, "v1", "semantic-pairs-v1.tsv", digest, "train", i + 1)
            };
            Corpus.Validate(rows[i]);
        }
        return rows;
    }

    private static void Isolate(TrainingRow[] rows, TrainingRow[] frozen, RunBudget budget)
    {
        budget.Check();
        if (rows.Length is < 2 or > 2 * PairCount || (rows.Length & 1) != 0 || frozen.Length > BiasRows.Maximum)
            throw new InvalidDataException("Bounded complete pairs required.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var states = new HashSet<string>(StringComparer.Ordinal);
        var prompts = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Length; i += 2)
        {
            budget.Check();
            var a = rows[i];
            var b = rows[i + 1];
            if (a.Split != "train" || b.Split != "train" || a.Family != b.Family || a.Language != b.Language ||
                a.Instruction != b.Instruction || a.Target is not [0f, 1f] || b.Target is not [1f, 0f] ||
                !ids.Add(a.RecordId) || !ids.Add(b.RecordId) || !families.Add(a.Family) ||
                !states.Add(BiasRows.StateKey(a.State)) || !states.Add(BiasRows.StateKey(b.State)) ||
                !prompts.Add(BiasRows.StateKey(a.Instruction)))
                throw new InvalidDataException("Duplicate or malformed contrast training pair.");
        }
        void Exclude(TrainingRow row, bool probe)
        {
            budget.Check();
            if (ids.Contains(row.RecordId) || families.Contains(row.Family) ||
                states.Contains(BiasRows.StateKey(row.State)) || (probe && prompts.Contains(BiasRows.StateKey(row.Instruction))))
                throw new InvalidDataException("Contrast training overlaps original data or a development probe.");
        }
        var probes = CorpusWorkflow.ProbeRows(budget);
        if (probes.Length != 6) throw new InvalidDataException("Expected six frozen probe pairs.");
        foreach (var probe in probes)
        {
            Exclude(probe.Positive, true);
            Exclude(probe.Negative, true);
        }
        for (int i = 0; i < frozen.Length; i++)
        {
            Exclude(frozen[i], false);
            if ((i + 1) % 4096 == 0) Console.WriteLine($"Pair isolation checked={i + 1}/{frozen.Length}");
        }
    }

    internal static void Check(RunBudget budget)
    {
        void Reject(Action action)
        {
            budget.Check();
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("Invalid contrast training data accepted.");
        }
        var tiny = Generate(1, budget);
        var probe = CorpusWorkflow.ProbeRows(budget)[0].Positive;
        Isolate(tiny, [probe], budget);
        Reject(() => Build([probe], budget));
        Reject(() => Isolate(tiny, [probe with { RecordId = tiny[0].RecordId }], budget));
        Reject(() => Isolate(tiny, [probe with { Family = tiny[1].Family }], budget));
        Reject(() => Isolate(tiny, [probe with { State = " " + tiny[0].State + " " }], budget));
        Reject(() => Isolate([tiny[0] with { State = probe.State }, tiny[1]], [], budget));
        Reject(() => Isolate([tiny[0], tiny[1] with { Target = [0f, 1f] }], [], budget));
        var all = Generate(PairCount, budget);
        Isolate(all, [], budget);
        if (all.Length != 64 || all.Count(x => x.Language == "zh") != 32 ||
            all[0].Source!.FileSha256 != Generate(PairCount, budget)[0].Source!.FileSha256)
            throw new InvalidDataException("Contrast training source differs.");
        Console.WriteLine("PASS training pairs: 16 zh and 16 en, polarity, source, state, family, ID and probe isolation.");
    }
}
