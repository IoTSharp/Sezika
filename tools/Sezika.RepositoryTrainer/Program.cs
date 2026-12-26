using System.Diagnostics;
using System.Text.Json;
using Sezika;
using Sezika.RepositoryTrainer;

if(args.Length==0||args[0]=="help")
{
    Console.WriteLine("RepositoryTrainer prepare --dataset <checkout> --output <fresh-derived> --dataset-commit <40hex> [--max-records 100000] [--pilot true]");
    Console.WriteLine("RepositoryTrainer lengths --data <derived> --tokenizer <json> --output <fresh-json> [--max-tokens 8192]");
    Console.WriteLine("RepositoryTrainer admit-lengths --data <derived> --lengths <report> --output <fresh-derived>");
    Console.WriteLine("RepositoryTrainer attach-notices --dataset <checkout> --data <existing-derived> (adds source notices; preserves data bytes)");
    Console.WriteLine("RepositoryTrainer corpus-check|corpus-export --corpus <root> --corpus-sha <64hex> --bindings-sha <64hex> --output <fresh-path> [--max-records 30000000] [--per-source 10000 --dataset-commit <40hex>]");
    Console.WriteLine("RepositoryTrainer lengths-corpus --corpus <root> --corpus-sha <64hex> --bindings-sha <64hex> --tokenizer <json> --output <scan-directory> [--source-policy <json> --source-policy-sha <64hex> --resume true --chunk-rows 4096 --stage-chunks 64 --max-tokens 8192 --max-records 50000000]");
    Console.WriteLine("RepositoryTrainer admit-corpus-lengths --corpus <root> --corpus-sha <64hex> --bindings-sha <64hex> --scan <complete-directory> --scan-sha <64hex> --source-policy <json> --source-policy-sha <64hex> --third-party-notice <original> --third-party-notice-sha <64hex> --output <fresh-derived-corpus>");
    Console.WriteLine("RepositoryTrainer profile-corpus|train-corpus --plan <fixed-json> --output <fresh-directory> [--profile <same-instance-profile> --resume <checkpoint-directory> --stage-updates <1..800000000> --gpu-uuid <32hex> --resident true --stop-file <safe-stop-path> --checkpoint-every <1..1000000>]");
    Console.WriteLine("RepositoryTrainer validate-corpus --plan <same-json> --package <saved-directory> --package-sha <64hex> --output <fresh-json> [--gpu-uuid <32hex>]");
    Console.WriteLine("RepositoryTrainer diagnose-checkpoint --plan <same-json> --checkpoint <immutable-intermediate-directory> --cursor-sha <64hex> --output <fresh-json> [--gpu-uuid <32hex>] (development only)");
    Console.WriteLine("RepositoryTrainer diagnostic-check --output <fresh-json> (bounded synthetic sampling and metric checks, no GPU)");
    Console.WriteLine("RepositoryTrainer collect-open --source intent|reasoning|bank|bank-panels|multilingual|unseen --output <fresh-directory> [--archive <original archive or prior multilingual directory for unseen>] --timeout-seconds 420");
    Console.WriteLine("RepositoryTrainer unseen-check (synthetic exclusions only)");
    Console.WriteLine("RepositoryTrainer open-set-check | mask-check | mix-check --data <root> --multilingual-sha <sha>. For open-profile/train/evaluate use --permutation multilingual|withhold|unicode|unicode-withhold|hybrid-17|hybrid-43 --multilingual-sha <sha> for 384 MASSIVE updates and full development evaluation.");
    Console.WriteLine("RepositoryTrainer bank-panels --data <open-root> --bank-sha <panels sha> --base-model <mmBERT> --gpu-uuid <uuid> --output <fresh> --timeout-seconds 1200");
    Console.WriteLine("RepositoryTrainer language-transfer-check --data <root> [--additional <unseen rows.jsonl>] | language-transfer --data <root> --base-model <mmBERT> --gpu-uuid <uuid> --output <fresh> --checkpoint <directory> --checkpoint-sha <sha> --trainer-sha <sha> [--additional <unseen rows.jsonl>]");
    Console.WriteLine("RepositoryTrainer bank-probe --data <open-root> --bank-sha <rows sha> --base-model <mmBERT> --gpu-uuid <uuid> --output <fresh> --timeout-seconds 600");
    Console.WriteLine("RepositoryTrainer open-profile|open-train|open-evaluate --data <root> --base-model <mmBERT> --gpu-uuid <pinned> --output <fresh> [--profile <receipt> --profile-sha <sha> --checkpoint <saved> --checkpoint-sha <sha> --updates <stage size> --per-source <evaluation sample>]");
    Console.WriteLine("RepositoryTrainer corpus-schedule-check --output <fresh-json> (bounded synthetic and gzip scheduling/resume checks; no GPU)");
    Console.WriteLine("RepositoryTrainer corpus-launch-check --plan <balanced v3/v4/v5 plan> --count <1..4096> --output <fresh-json> (strict Unicode training prefix, verifies all shards at 17 or more)");
    Console.WriteLine("RepositoryTrainer corpus-recipe-check (synthetic v4/v5 weighted loss and Choice ID checks, no GPU)");
    Console.WriteLine("RepositoryTrainer corpus-source-policy-check|corpus-length-scan-check --output <fresh-json> (bounded synthetic admission, interruption and tamper checks; no GPU)");
    Console.WriteLine("RepositoryTrainer corpus-length-pilot --corpus <root> --corpus-sha <64hex> --bindings-sha <64hex> --tokenizer <json> --source-policy <json> --source-policy-sha <64hex> --per-source 32 --output <fresh-json> (bounded preprocessing diagnostic; no full coverage or GPU claim)");
    Console.WriteLine("RepositoryTrainer profile|train --plan <pinned-json> --output <fresh-directory> [--profile <real-base-profile>] [--resume <complete-checkpoint>]");
    Console.WriteLine("RepositoryTrainer validate --plan <same-json> --package <saved-package> --package-sha <64hex> --output <fresh-json>");
    Console.WriteLine("RepositoryTrainer predict-package --package <new-run-directory> --package-sha <64hex> --cases <json> --cases-sha <64hex> --gpu-uuid <32hex> --output <fresh-json> [--max-cases 512] [--max-tokens 1024] [--owned-mib 4096]");
    Console.WriteLine("RepositoryTrainer evaluate-baseline --base-model <directory> --head <asset> --head-sha <64hex> --baseline-report <json> --baseline-report-sha <64hex> --cases <json> --cases-sha <64hex> --gpu-uuid <32hex> --output <fresh-json>");
    Console.WriteLine("RepositoryTrainer serial-check --parent-plan <v5-plan> | serial-plan --parent <old-root> --run-id <new-id> --commit <source-sha> --output <new-plan>");
    Console.WriteLine("RepositoryTrainer serial-handoff --parent <old-root> --report-sha <last-verified> --resume <old-checkpoint> --plan <new-plan> --profile <new-profile> --stage-updates <1..64> --output <new-stage> --stop-file <stop>");
    Console.WriteLine("RepositoryTrainer ordered-check --parent-plan <serial-plan> | ordered-plan --parent <serial-root> --run-id <new-id> --commit <source-base-sha> --source-manifest <snapshot-manifest> --output <new-plan>");
    Console.WriteLine("RepositoryTrainer ordered-handoff --parent <serial-root> --report-sha <last-verified> --resume <old-checkpoint> --plan <new-plan> --profile <new-profile> --stage-updates <1..64> --output <new-stage> --stop-file <stop>");
    Console.WriteLine("RepositoryTrainer adaptive-check | adaptive-plan | adaptive-handoff use the ordered command options with the pinned ordered v5 predecessor.");
    Console.WriteLine("RepositoryTrainer storage-check --output <fresh-directory> (tiny synthetic GPU save/reload/resume)");return 0;
}
var options=new Dictionary<string,string>(StringComparer.Ordinal);
if(args.Length>35||args.Length%2==0)throw new ArgumentException("At most17 named pairs.");
for(var i=1;i<args.Length;i+=2)if(!args[i].StartsWith("--",StringComparison.Ordinal)||!options.TryAdd(args[i],args[i+1]))throw new ArgumentException("Duplicate or invalid option.");
string Need(string name)=>options.TryGetValue(name,out var value)?value:throw new ArgumentException("Missing "+name);
int Number(string name,int fallback,int min,int max){var value=options.TryGetValue(name,out var text)?int.Parse(text):fallback;if(value<min||value>max)throw new ArgumentOutOfRangeException(name);return value;}
long LongNumber(string name,long fallback,long min,long max){var value=options.TryGetValue(name,out var text)?long.Parse(text,System.Globalization.CultureInfo.InvariantCulture):fallback;if(value<min||value>max)throw new ArgumentOutOfRangeException(name);return value;}
using var budget=new RunBudget(Number("--timeout-seconds",900,1,86400),options.GetValueOrDefault("--cancel-file"));
try
{
    if (args[0] is "serial-check" or "ordered-check" or "adaptive-check" or
        "serial-plan" or "ordered-plan" or "adaptive-plan" or
        "serial-handoff" or "ordered-handoff" or "adaptive-handoff")
    {
        var mode = args[0] switch
        {
            "serial-check" or "serial-plan" or "serial-handoff" => CorpusWorkflow.SerialFp32Mode,
            "ordered-check" or "ordered-plan" or "ordered-handoff" => CorpusWorkflow.OrderedFp32Mode,
            _ => CorpusWorkflow.AdaptiveFp32Mode
        };
        if (args[0].EndsWith("-check", StringComparison.Ordinal))
            CorpusWorkflow.CheckHandoff(Need("--parent-plan"),budget,mode);
        else if (args[0].EndsWith("-plan", StringComparison.Ordinal))
            CorpusWorkflow.PrepareSerial(Need("--parent"),Need("--run-id"),Need("--commit"),Need("--output"),budget,
                mode, mode == CorpusWorkflow.SerialFp32Mode ? null : Need("--source-manifest"));
        else
            CorpusWorkflow.Run("train-corpus",Need("--plan"),Need("--output"),Need("--profile"),Need("--resume"),
                Number("--stage-updates",0,1,64),budget,stopFile:Need("--stop-file"),
                parent:new SerialParent(Need("--parent"),Need("--report-sha"),mode));
        return 0;
    }
    if(args[0]=="corpus-schedule-check"){CorpusWorkflow.SchedulerChecks(Need("--output"),budget);return 0;}
    if(args[0]=="corpus-recipe-check"){Console.WriteLine($"v4/v5 recipe checks={CorpusRecipe.Check(budget)}");return 0;}
    if(args[0]=="corpus-launch-check"){CorpusWorkflow.LaunchCheck(Need("--plan"),Need("--output"),Number("--count",1,1,4096),budget);return 0;}
    if(args[0]=="diagnostic-check"){CorpusWorkflow.DiagnosticChecks(Need("--output"),budget);return 0;}
    if(args[0]=="open-set-check"){Console.WriteLine($"metrics checks={OpenSetMetrics.SelfTest(budget)}");return 0;}
    if(args[0]=="mask-check"){CorpusWorkflow.CheckMask(budget);return 0;}
    if(args[0]=="unseen-check"){MultilingualSource.CheckUnseen(budget);return 0;}
    if(args[0]=="mix-check"){CorpusWorkflow.CheckMultilingual(Need("--data"),Need("--multilingual-sha"),budget);return 0;}
    if(args[0]=="language-transfer-check"){CorpusWorkflow.CheckLanguageTransfer(Need("--data"),budget,options.GetValueOrDefault("--additional"));return 0;}
    if(args[0]=="language-transfer")
    {
        CorpusWorkflow.LanguageTransfer(Need("--data"),Need("--base-model"),Need("--gpu-uuid"),Need("--output"),
            Need("--checkpoint"),Need("--checkpoint-sha"),Need("--trainer-sha"),budget,options.GetValueOrDefault("--additional"));
        return 0;
    }
    if(args[0]=="permutation-check"){Console.WriteLine($"permutation checks={ChoicePermutation.Check(budget)}");return 0;}
    if(args[0] is "bank-probe" or "bank-panels")
    {
        CorpusWorkflow.BankProbe(Need("--data"),Need("--bank-sha"),Need("--base-model"),Need("--gpu-uuid"),Need("--output"),budget,args[0]=="bank-panels");
        return 0;
    }
    if(args[0] is "open-profile" or "open-train" or "open-evaluate")
    {
        CorpusWorkflow.OpenExperiment(args[0],Need("--data"),Need("--base-model"),Need("--gpu-uuid"),Need("--output"),
            options.GetValueOrDefault("--profile"),options.GetValueOrDefault("--profile-sha"),
            options.GetValueOrDefault("--checkpoint"),options.GetValueOrDefault("--checkpoint-sha"),
            Number("--updates",32,1,CorpusWorkflow.MultiSteps),Number("--per-source",32,1,128),budget,
            options.GetValueOrDefault("--permutation","original"),options.GetValueOrDefault("--multilingual-sha"));
        return 0;
    }
    if(args[0]=="collect-open")
    {
        var root=Need("--output");
        if(Directory.Exists(root)||File.Exists(root))throw new IOException("New archive required.");
        Directory.CreateDirectory(root);
        var rows=Need("--source") switch
        {
            "intent"=>OpenIntent.CollectAsync(root,budget).GetAwaiter().GetResult(),
            "reasoning"=>OpenReasoning.CollectAsync(root,budget).GetAwaiter().GetResult(),
            "bank"=>BankTransfer.CollectAsync(root,budget,options.GetValueOrDefault("--archive")).GetAwaiter().GetResult(),
            "bank-panels"=>BankTransfer.Panels(Need("--archive"),root,budget),
            "multilingual"=>MultilingualSource.CollectAsync(root,budget,options.GetValueOrDefault("--archive")).GetAwaiter().GetResult(),
            "unseen"=>MultilingualSource.CollectUnseenAsync(root,budget,Need("--archive")).GetAwaiter().GetResult(),
            _=>throw new ArgumentException("Choose intent, reasoning, bank, bank-panels or multilingual.")
        };
        if(rows.Length is <2 or >6000)throw new InvalidDataException("Open dataset count.");
        var path=Data.Within(root,"rows.jsonl");
        using(var file=new StreamWriter(new FileStream(path,FileMode.CreateNew)))
        foreach(var row in rows)
        {
            budget.Check();Corpus.Validate(row);
            file.WriteLine(JsonSerializer.Serialize(row,TrainerJson.Default.TrainingRow));
        }
        Console.WriteLine($"train={rows.Count(r=>r.Split=="train")},development={rows.Count(r=>r.Split=="development")},sha256={Data.FileHash(path,budget)}");
        return 0;
    }
    if(args[0]=="diagnose-checkpoint")
    {
        CorpusWorkflow.DiagnoseCheckpoint(Need("--plan"),Need("--checkpoint"),Need("--cursor-sha"),
            Need("--output"),options.GetValueOrDefault("--gpu-uuid"),budget);
        return 0;
    }
    if(args[0]=="corpus-source-policy-check"){CorpusSourcePolicyChecks.Run(Need("--output"),budget);return 0;}
    if(args[0]=="corpus-length-scan-check"){CorpusLengthScanChecks.Run(Need("--output"),budget);return 0;}
    if(args[0]=="corpus-length-pilot")
    {
        var corpus=new Corpus(Need("--corpus"),Need("--corpus-sha"),Need("--bindings-sha"),budget);
        var tokenizer=new TokenizerJson(Need("--tokenizer"),32768,budget.Token);var policy=new CorpusSourcePolicy(Need("--source-policy"),Need("--source-policy-sha"),budget);
        CorpusLengthPilot.Run(corpus,tokenizer,policy,Number("--max-tokens",8192,2,8192),Number("--per-source",32,1,128),Need("--output"),budget);return 0;
    }
    if(args[0]=="admit-corpus-lengths")
    {
        var corpus=new Corpus(Need("--corpus"),Need("--corpus-sha"),Need("--bindings-sha"),budget);
        CorpusLengthScan.Admit(corpus,Need("--bindings-sha"),Need("--scan"),Need("--scan-sha"),Need("--output"),
            Need("--source-policy"),Need("--source-policy-sha"),Need("--third-party-notice"),Need("--third-party-notice-sha"),budget);return 0;
    }
    if(args[0]=="lengths-corpus")
    {
        var corpus=new Corpus(Need("--corpus"),Need("--corpus-sha"),Need("--bindings-sha"),budget);
        var policyPath=options.GetValueOrDefault("--source-policy");var policySha=options.GetValueOrDefault("--source-policy-sha");
        if((policyPath is null)!=(policySha is null))throw new ArgumentException("Source policy path and pinned SHA must be supplied together.");
        if(policyPath is null)
        {
            if(options.ContainsKey("--resume")||options.ContainsKey("--chunk-rows")||options.ContainsKey("--stage-chunks"))throw new ArgumentException("Resumable length scanning requires a pinned source policy.");
            CorpusWorkflow.Lengths(corpus,Need("--bindings-sha"),Need("--tokenizer"),Number("--max-tokens",8192,2,8192),LongNumber("--max-records",50000000,1,50000000),Need("--output"),budget);return 0;
        }
        var policy=new CorpusSourcePolicy(policyPath,policySha!,budget);
        var resume=options.GetValueOrDefault("--resume","false");
        if(resume is not("true" or "false"))throw new ArgumentException("Length scan resume must be true or false.");
        var tokenizerPath=Need("--tokenizer");var tokenizer=new TokenizerJson(tokenizerPath,32768,budget.Token);
        CorpusLengthScan.Run(corpus,Need("--bindings-sha"),tokenizerPath,tokenizer,Number("--max-tokens",8192,2,8192),
            LongNumber("--max-records",50000000,1,50000000),Need("--output"),resume=="true",Number("--chunk-rows",4096,1,50000),
            Number("--stage-chunks",64,1,32768),policyPath,policy.Sha256,policy.Failure,budget);return 0;
    }
    if(args[0] is "profile-corpus" or "train-corpus")
    {
        CorpusWorkflow.Run(args[0],Need("--plan"),Need("--output"),options.GetValueOrDefault("--profile"),options.GetValueOrDefault("--resume"),LongNumber("--stage-updates",0,0,Sezika.Cuda.FullEncoderUpdateLimit.MaximumUpdates),budget,options.GetValueOrDefault("--gpu-uuid"),bool.Parse(options.GetValueOrDefault("--resident","false")),options.GetValueOrDefault("--stop-file"),options.ContainsKey("--checkpoint-every")?Number("--checkpoint-every",0,1,1000000):null);return 0;
    }
    if(args[0]=="validate-corpus")
    {
        CorpusWorkflow.Validate(Need("--package"),Need("--package-sha"),Need("--plan"),Need("--output"),budget,options.GetValueOrDefault("--gpu-uuid"));return 0;
    }
    if(args[0]=="data-check")
    {
        var data=Data.Open(Need("--data"),budget);
        Data.WriteNew(Need("--output"),data.Manifest,TrainerJson.Default.DataManifest);
        Console.WriteLine($"data opened={data.Rows.Length};manifest={data.ManifestSha256};GPU training=NOT_RUN");return 0;
    }
    if(args[0] is "corpus-check" or "corpus-export")
    {
        var corpus=new Corpus(Need("--corpus"),Need("--corpus-sha"),Need("--bindings-sha"),budget);
        if(args[0]=="corpus-check")Data.WriteNew(Need("--output"),corpus.Check(Number("--max-records",30000000,1,50000000),budget),TrainerJson.Default.CorpusCheck);
        else corpus.Export(Need("--output"),Need("--dataset-commit"),Number("--per-source",10000,1,50000),budget);
        return 0;
    }
    if(args[0]=="evaluate-baseline")
    {
        Acceptance.Baseline(Need("--base-model"),Need("--head"),Need("--baseline-report"),Need("--head-sha"),Need("--baseline-report-sha"),
            Need("--cases"),Need("--cases-sha"),Need("--gpu-uuid"),Number("--max-cases",512,1,4096),Number("--max-tokens",1024,2,8192),
            (ulong)Number("--owned-mib",4096,1536,6144)*1024*1024,Need("--output"),budget);return 0;
    }
    if(args[0]=="predict-package")
    {
        Acceptance.Run(Need("--package"),Need("--package-sha"),Need("--cases"),Need("--cases-sha"),Need("--gpu-uuid"),
            Number("--max-cases",512,1,4096),Number("--max-tokens",1024,2,8192),(ulong)Number("--owned-mib",4096,1536,6144)*1024*1024,Need("--output"),budget);return 0;
    }
    if(args[0]=="storage-check"){StorageChecks.Run(Need("--output"),budget);return 0;}
    if(args[0]=="attach-notices"){Data.AttachNotices(Need("--dataset"),Need("--data"),budget);return 0;}
    if(args[0] is "profile" or "train"){Workflow.Run(args[0],Need("--plan"),Need("--output"),options.GetValueOrDefault("--profile"),options.GetValueOrDefault("--resume"),budget);return 0;}
    if(args[0]=="validate"){Workflow.Validate(Need("--package"),Need("--package-sha"),Need("--plan"),Need("--output"),budget);return 0;}
    if(args[0]=="admit-lengths"){var manifest=Data.AdmitLengths(Need("--data"),Need("--lengths"),Need("--output"),budget);Console.WriteLine(JsonSerializer.Serialize(manifest,TrainerJson.Default.DataManifest));return 0;}
    if(args[0]=="prepare")
    {
        var manifest=Data.Prepare(Need("--dataset"),Need("--output"),Need("--dataset-commit"),Number("--max-records",100000,1,1000000),options.GetValueOrDefault("--pilot")=="true",budget);
        Console.WriteLine(JsonSerializer.Serialize(manifest,TrainerJson.Default.DataManifest));return 0;
    }
    if(args[0]=="lengths")
    {
        var input=Data.Open(Need("--data"),budget);var tokenizer=new TokenizerJson(Need("--tokenizer"),budget.Token);var max=Number("--max-tokens",8192,2,8192);var rows=new List<LengthRow>();
        foreach(var row in input.Rows)
        {
            budget.Check();try{var request=Data.Request(row,out var question);var sequence=IndependentDecisionV1SequenceBuilder.Build(tokenizer,request,question,new IndependentDecisionSequenceOptions{MaxTokens=max},budget.Token);rows.Add(new(row.RecordId,sequence.TokenIds.Length,true,null));}
            catch(DecisionException error){rows.Add(new(row.RecordId,null,false,error.Code));}
            if(rows.Count%1000==0)Console.WriteLine($"strict lengths {rows.Count}/{input.Rows.Length}");
        }
        var rejected=rows.Count(r=>!r.Accepted);var report=new LengthReport(rejected==0?"PASS_strict_lengths_only":"FAIL_preserve_overlength_records",max,rows.Count,rows.Count-rejected,rejected,input.ManifestSha256,rows.ToArray());
        Data.WriteNew(Need("--output"),report,TrainerJson.Default.LengthReport);Console.WriteLine($"lengths accepted={report.Accepted}/{report.Total};training=NOT_RUN");return rejected==0?0:3;
    }
    throw new ArgumentException("Unknown command.");
}
catch(OperationCanceledException){Console.Error.WriteLine("Cancelled or bounded deadline exceeded.");return 124;}
catch(Exception error){Console.Error.WriteLine(error.ToString());return 1;}

namespace Sezika.RepositoryTrainer
{
    internal sealed class RunBudget:IDisposable
    {
        private readonly CancellationTokenSource _source;private readonly Stopwatch _watch=Stopwatch.StartNew();private readonly int _seconds;private readonly string? _cancel;
        private readonly ConsoleCancelEventHandler _handler;
        internal CancellationToken Token=>_source.Token;
        internal string? CancelFile=>_cancel;
        internal double RemainingSeconds=>Math.Max(0,_seconds-_watch.Elapsed.TotalSeconds);
        internal RunBudget(int seconds,string? cancel){_seconds=seconds;_cancel=cancel;_source=new(TimeSpan.FromSeconds(seconds));_handler=(_,e)=>{e.Cancel=true;_source.Cancel();};Console.CancelKeyPress+=_handler;}
        internal void Check(){Token.ThrowIfCancellationRequested();if(_watch.Elapsed.TotalSeconds>=_seconds||(_cancel is not null&&File.Exists(_cancel)))throw new OperationCanceledException("Task deadline or cancel file.");}
        public void Dispose(){Console.CancelKeyPress-=_handler;_source.Dispose();}
    }
}
