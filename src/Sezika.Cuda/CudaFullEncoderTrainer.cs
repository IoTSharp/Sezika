using System.Diagnostics;
using System.Runtime.ExceptionServices;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda;

public sealed record FullEncoderParameter(string Name, int[] Shape, int Elements, bool WeightDecay, bool IsHead);
public sealed record FullEncoderExample(int[] Ids, int[] Markers, MarkerQuestionType Type, float[] Target);
public sealed record FullEncoderGradientResult(double Loss, int TokenCount, int CandidateCount, long CompletedUpdates, string BackwardSourceSha256, string BackwardManifestSha256);
public sealed record FullEncoderPrediction(double Loss,float[] Probabilities);
public enum FullEncoderStateKind { Weight, FirstMoment, SecondMoment }

/// <summary>FP32 full-encoder reverse pass with per-layer recomputation and static PTX/Driver kernels.
/// Engineering path: callers must separately validate numerical gradients, real GPU execution and model quality.</summary>
/// <remarks>The caller must serialize all operations and disposal on this trainer and its CUDA device.</remarks>
public sealed partial class CudaFullEncoderTrainer : IDisposable
{
    public static string BackwardManifestSha256=>CudaEncoderBackwardKernels.ManifestSha256;
    private readonly CudaDevice _device;
    private readonly CudaKernels _forward;
    private readonly CudaEncoderBackwardKernels _backward;
    private readonly List<Parameter> _parameters=new(135);
    private readonly List<CudaDeviceBuffer> _owned=new(550);
    private readonly Layer[] _layers;
    private Parameter _embedding;
    private readonly Parameter _embeddingNorm,_finalNorm,_head;
    // Packed loss values are written by physical groups and read once after the
    // complete logical batch. Keep this outside Frame because a shape change can
    // replace the frame while the same logical batch is still being accumulated.
    private readonly CudaDeviceBuffer? _packedLosses;
    private readonly CudaDeviceBuffer _finiteStatus;
    private readonly ulong _maximumBytes;
    private readonly bool _optimized;
    private readonly int _synchronizationInterval;
    internal long LayerSynchronizationCount { get; private set; }
    internal long PackedLossReadbacks { get; private set; }
    private bool _disposed,_busy,_poisoned,_hasGradient,_pendingBatch,_discarded;
    private long _updates;
    private int _activeMask;
    private bool? _activeOnly;
    public HeadUpdateCounts CompletedHeadUpdates { get; private set; }
    private Frame? _frame;
    private int _workspaceStart;
    public int WorkspaceGeneration { get; private set; }
    public ModernBertConfig Config { get; }
    public IReadOnlyList<FullEncoderParameter> Parameters => _parameters.Select(p=>p.Info).ToArray();
    public long CompletedUpdates=>_updates;
    public string DeviceUuid=>_device.Info.Uuid;

    public CudaFullEncoderTrainer(CudaDevice device,ModernBertConfig config,ModernBertWeights weights,
        float[]? initialHead=null,ulong maximumOwnedBytes=24UL*1024*1024*1024,CancellationToken cancellationToken=default)
        :this(device,config,weights,initialHead,maximumOwnedBytes,cancellationToken,true){}

    /// <summary>Experimental synchronization cadence for forward, backward and evaluation.
    /// Use 1 for the default or 4 to queue up to four ordered layers before waiting.
    /// Cancellation cannot interrupt work already submitted to the driver.</summary>
    public CudaFullEncoderTrainer(CudaDevice device,ModernBertConfig config,ModernBertWeights weights,
        int synchronizationInterval,float[]? initialHead=null,ulong maximumOwnedBytes=24UL*1024*1024*1024,
        CancellationToken cancellationToken=default)
        :this(device,config,weights,initialHead,maximumOwnedBytes,cancellationToken,true,synchronizationInterval){}

    // Internal reference path keeps the original scalar kernels for tiny differential checks.
    internal CudaFullEncoderTrainer(CudaDevice device,ModernBertConfig config,ModernBertWeights weights,
        float[]? initialHead,ulong maximumOwnedBytes,CancellationToken cancellationToken,bool optimized)
        :this(device,config,weights,initialHead,maximumOwnedBytes,cancellationToken,optimized,1){}

    internal CudaFullEncoderTrainer(CudaDevice device,ModernBertConfig config,ModernBertWeights weights,
        float[]? initialHead,ulong maximumOwnedBytes,CancellationToken cancellationToken,bool optimized,int synchronizationInterval,
        EncoderExperiment? experiment = null)
    {
        ArgumentNullException.ThrowIfNull(device);ArgumentNullException.ThrowIfNull(config);ArgumentNullException.ThrowIfNull(weights);
        if(synchronizationInterval is not (1 or 4))throw new ArgumentOutOfRangeException(nameof(synchronizationInterval));
        _synchronizationInterval=synchronizationInterval;
        if (experiment is not null && (!optimized || experiment.GroupSize is < 1 or > 8 ||
            experiment.ExtraActivationBytes > 1024UL * 1024 * 1024 ||
            experiment.GlobalHeadChunk < 0 || experiment.GlobalHeadChunk > config.HeadCount ||
            experiment.StageMomentsFrom is < 0 or > 8192 ||
            experiment.OrderedGroups && (experiment.HalfInputs || experiment.GlobalHeadChunk != 0) ||
            experiment.AdaptiveActivations && (!experiment.OrderedGroups || experiment.TrimLongWorkspace ||
                experiment.StageMomentsFrom != 0) ||
            experiment.ShortCacheRows != 0 && (experiment.ShortCacheRows is < 2 or > 1024 ||
                (experiment.GroupSize != 1 && !experiment.OrderedGroups) || experiment.GlobalHeadChunk != 0)))
            throw new ArgumentOutOfRangeException(nameof(experiment));
        _experiment = experiment;
        config.Validate();weights.Validate(config);
        if(maximumOwnedBytes is <1048576 or >25769803776)throw new ArgumentOutOfRangeException(nameof(maximumOwnedBytes));
        if(initialHead is not null&&(initialHead.Length!=3*config.HiddenSize||initialHead.Any(v=>!float.IsFinite(v))))throw new ArgumentException("Finite three-row head required.");
        Config=config;_device=device;_maximumBytes=maximumOwnedBytes;_layers=new Layer[config.LayerCount];_optimized=optimized;
        _forward=new CudaKernels(device,cancellationToken,synchronizeEachLaunch:!optimized);
        try
        {
            _backward=new CudaEncoderBackwardKernels(device,cancellationToken,synchronizeEachLaunch:!optimized,
                performance:experiment is not null);
            _embedding=Add("model.embeddings.tok_embeddings.weight",[config.VocabularySize,config.HiddenSize],weights.TokenEmbeddings,true,false,cancellationToken);
            _embeddingNorm=Add("model.embeddings.norm.weight",[config.HiddenSize],weights.EmbeddingNorm,false,false,cancellationToken);
            _finalNorm=Add("model.final_norm.weight",[config.HiddenSize],weights.FinalNorm,false,false,cancellationToken);
            for(var i=0;i<_layers.Length;i++)
            {
                cancellationToken.ThrowIfCancellationRequested();var l=weights.Layers[i];var prefix=$"model.layers.{i}.";
                var norm=l.AttentionNorm is null?null:Add(prefix+"attn_norm.weight",[config.HiddenSize],l.AttentionNorm,false,false,cancellationToken);
                _layers[i]=new(norm,Add(prefix+"attn.Wqkv.weight",[3*config.HiddenSize,config.HiddenSize],l.Qkv,true,false,cancellationToken),
                    Add(prefix+"attn.Wo.weight",[config.HiddenSize,config.HiddenSize],l.AttentionOutput,true,false,cancellationToken),
                    Add(prefix+"mlp_norm.weight",[config.HiddenSize],l.MlpNorm,false,false,cancellationToken),
                    Add(prefix+"mlp.Wi.weight",[2*config.IntermediateSize,config.HiddenSize],l.MlpUp,true,false,cancellationToken),
                    Add(prefix+"mlp.Wo.weight",[config.HiddenSize,config.IntermediateSize],l.MlpDown,true,false,cancellationToken));
            }
            _head=Add("head.linear.weight",[3,config.HiddenSize],initialHead??new float[3*config.HiddenSize],true,true,cancellationToken);
            _packedLosses=experiment is null ? null : Allocate(64);
            _finiteStatus=Allocate(optimized?1:(_parameters.Max(p=>p.Info.Elements)+4095)/4096);
            _workspaceStart=_owned.Count;
            _device.Synchronize();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch { Dispose(); throw; }
    }
    private CudaDeviceBuffer Allocate(int count)
    {
        var bytes=checked((ulong)count*4);var snapshot=_device.GetMemorySnapshot();
        if(count<=0||snapshot.OwnedBytes>_maximumBytes||bytes>_maximumBytes-snapshot.OwnedBytes)throw new DecisionException("full_training_memory_budget","Full training owned-memory budget exceeded.");
        var result=_device.Allocate(checked((nuint)bytes));_owned.Add(result);return result;
    }
    private Parameter Add(string name,int[] shape,float[] source,bool decay,bool head,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(_parameters.Count>=387)throw new InvalidDataException("Parameter count bound.");
        var p=new Parameter(new(name,shape,source.Length,decay,head),Allocate(source.Length),Allocate(source.Length),Allocate(source.Length),Allocate(source.Length));
        _parameters.Add(p);_device.CopyToDevice(p.Weight,source);
        foreach(var b in new[]{p.Gradient,p.First,p.Second})_backward.Run(EncoderBackwardKernel.Clear,source.Length,[K.View(b),K.Int(source.Length)]);
        return p;
    }
    private static void CheckDeadline(CancellationToken token,Stopwatch watch,int seconds)
    {
        token.ThrowIfCancellationRequested();if(watch.Elapsed.TotalSeconds>=seconds)throw new TimeoutException("Full encoder step deadline.");
    }
    private void Check(CancellationToken token,Stopwatch watch,int seconds)
    {
        CheckDeadline(token,watch,seconds);
        if (_experiment is not null)
        {
            // The same context owns every buffer. Avoid cuMemGetInfo on the hot path.
            var owned = _device.OwnedResources;
            if (owned.Bytes > _maximumBytes || owned.ReleaseFailures != 0)
                throw new DecisionException("full_training_resources_invalid", "Invalid training buffer ownership.");
            return;
        }
        var snapshot=_device.GetMemorySnapshot();if(snapshot.OwnedBytes>_maximumBytes||snapshot.ReleaseFailureCount!=0)throw new DecisionException("full_training_resources_invalid","Owned bytes or CUDA release failures invalid.");
    }
    // A direction uses one preallocated frame and one CUDA stream. Each copy to a
    // saved boundary precedes the next use of Result, and replay consumes all
    // shared scratch before the next layer writes it. No allocation or host read
    // occurs inside a group. Poll cancellation before submitting every layer.
    private void BeginLayer(int completed,CancellationToken token,Stopwatch watch,int seconds)
    {
        if(completed%_synchronizationInterval==0)Check(token,watch,seconds);
        else CheckDeadline(token,watch,seconds);
    }
    private void EndLayer(int completed,CancellationToken token,Stopwatch watch,int seconds,bool reverse=false)
    {
        // The blocking loss read drains the same stream at the end of the group.
        if (_experiment is not null && reverse && completed == _layers.Length)
        {
            CheckDeadline(token,watch,seconds);
            return;
        }
        if(completed!=_layers.Length&&completed%_synchronizationInterval!=0)return;
        _device.Synchronize();
        LayerSynchronizationCount++;
        CheckDeadline(token,watch,seconds);
    }
    private void ForwardLayers(Frame f,CancellationToken token,Stopwatch watch,int seconds)
    {
        for(var i=0;i<_layers.Length;i++)
        {
            BeginLayer(i,token,watch,seconds);
            f.SelectLayer(i);
            LayerForward(i,f.Boundaries[i],f,token);
            Copy(f.Result,f.Boundaries[i+1],f.Rows*Config.HiddenSize);
            EndLayer(i+1,token,watch,seconds);
        }
    }
    private void Copy(CudaDeviceBuffer x,CudaDeviceBuffer y,int count)=>_backward.Run(EncoderBackwardKernel.Copy,count,[K.View(x),K.View(y),K.Int(count)]);
    private void DenseGradient(CudaDeviceBuffer x,Parameter p,CudaDeviceBuffer dy,CudaDeviceBuffer dx,int rows,int input,int output,
        ReadOnlySpan<ReductionSlice> slices, CancellationToken token)
    {
        if(!_optimized)
        {
            _backward.Run(EncoderBackwardKernel.LinearInput,rows*input,[K.View(dy),K.View(p.Weight),K.View(dx),K.Int(rows),K.Int(input),K.Int(output)]);
            _backward.Run(EncoderBackwardKernel.LinearWeight,input*output,[K.View(x),K.View(dy),K.View(p.Gradient),K.Int(rows),K.Int(input),K.Int(output)]);return;
        }
        Project(dy,p.Weight,dx,rows,output,input,1);
        if (slices.IsEmpty)
            Project(dy,x,p.Gradient,output,rows,input,2);
        else foreach (var slice in slices)
        {
            token.ThrowIfCancellationRequested();
            _backward.RegisterLinear(dy, x, p.Gradient, output, slice.Rows, input, 2, firstToken: slice.First);
        }
    }
    private void Project(CudaDeviceBuffer a,CudaDeviceBuffer b,CudaDeviceBuffer c,int rows,int shared,int columns,int mode)
    {
        if (_experiment is { } trial)
            _backward.RegisterLinear(a,b,c,rows,shared,columns,mode,trial.HalfInputs);
        else
            _backward.Linear(a,b,c,rows,shared,columns,mode);
    }
    private void Linear(CudaDeviceBuffer x,CudaDeviceBuffer weights,CudaDeviceBuffer output,int rows,int shared,int columns)
    {
        if(_optimized)Project(x,weights,output,rows,shared,columns,0);
        else _forward.Linear(x,weights,output,rows,shared,columns);
    }
    private void NormGradient(CudaDeviceBuffer x,Parameter p,CudaDeviceBuffer dy,CudaDeviceBuffer dx,Frame f,
        ReadOnlySpan<ReductionSlice> slices, CancellationToken token)
    {
        _backward.Run(EncoderBackwardKernel.NormInput,f.Rows,[K.View(x),K.View(p.Weight),K.View(dy),K.View(dx),K.View(f.Xhat),K.Int(f.Rows),K.Int(Config.HiddenSize),K.Float(Config.NormEpsilon)]);
        int h = Config.HiddenSize;
        if (slices.IsEmpty)
            _backward.Run(EncoderBackwardKernel.NormWeight,h,[K.View(f.Xhat),K.View(dy),K.View(p.Gradient),K.Int(f.Rows),K.Int(h)]);
        else foreach (var slice in slices)
        {
            token.ThrowIfCancellationRequested();
            int first = checked(slice.First * h), count = checked(slice.Rows * h);
            _backward.Run(EncoderBackwardKernel.NormWeight,h,
                [K.FloatSlice(f.Xhat, first, count), K.FloatSlice(dy, first, count), K.View(p.Gradient), K.Int(slice.Rows), K.Int(h)]);
        }
    }
    private void LayerForward(int index,CudaDeviceBuffer x,Frame f,CancellationToken token,bool replayForBackward=false)
    {
        var h=Config.HiddenSize;var n=f.Rows;var l=_layers[index];var global=index%Config.GlobalAttentionEvery==0;
        if(l.Norm is null)Copy(x,f.Norm,n*h);else _forward.Norm(x,l.Norm.Weight,null,f.Norm,n,h,Config.NormEpsilon);
        Linear(f.Norm,l.Qkv.Weight,f.Qkv,n,h,3*h);_forward.SplitQkv(f.Qkv,f.Q,f.K,f.V,n,h);
        var heads = Config.HeadCount;
        var theta = global ? Config.GlobalRopeTheta : Config.LocalRopeTheta;
        var window = global ? 0 : Config.LocalAttention / 2;
        if (_experiment is not null)
        {
            _backward.SegmentRope(f.Q,f.K,f.Bounds!,n,heads,h/heads,theta,inverse:false);
            _backward.SegmentForward(_forward,f.Q,f.K,f.V,f.P,f.Context,f.Bounds!,n,heads,h/heads,f.Longest,window,
                _experiment.GlobalHeadChunk,token);
        }
        else
        {
            _forward.Rope(f.Q,f.K,n,heads,h/heads,theta);
            _forward.AttentionScores(f.Q,f.K,f.P,n,heads,h/heads,window);
            _forward.Softmax(f.P,n*heads,n);
            _forward.AttentionContext(f.P,f.V,f.Context,n,heads,h/heads);
        }
        Linear(f.Context,l.Output.Weight,f.Update,n,h,h);Copy(x,f.Post,n*h);_forward.Add(f.Post,f.Update,n*h);
        _forward.Norm(f.Post,l.MlpNorm.Weight,null,f.Norm2,n,h,Config.NormEpsilon);
        Linear(f.Norm2,l.Up.Weight,f.Up,n,h,2*Config.IntermediateSize);_forward.GatedGelu(f.Up,f.Activated,n,Config.IntermediateSize);
        // The down-projection gradient consumes Activated and DY. Its output and
        // the residual are already represented by the saved next-layer boundary.
        if(_optimized&&replayForBackward)return;
        Linear(f.Activated,l.Down.Weight,f.Update,n,Config.IntermediateSize,h);Copy(f.Post,f.Result,n*h);_forward.Add(f.Result,f.Update,n*h);
    }
    private Frame Workspace(int rows,int longest=0)
    {
        if (longest == 0) longest = rows;
        // Only a single tiled sequence uses head chunks. Local attention and
        // mixed-length groups still address all heads, with their own stride.
        bool chunked = rows == longest && rows >= 64 && _experiment is { GlobalHeadChunk: > 0 };
        int scores = chunked
            ? checked(Math.Max(_experiment!.GlobalHeadChunk * rows * rows,
                Config.HeadCount * rows * Math.Min(rows, 2 * (Config.LocalAttention / 2) + 1)))
            : checked(Config.HeadCount * rows * longest);
        int requestedScores = scores;
        if(_frame is null||rows>_frame.Capacity||scores>_frame.ScoreCapacity)
        {
            // Total token count and score capacity may peak in different groups.
            // Retain both maxima only when the combined frame still fits.
            int capacity = rows;
            if (_experiment is not null && _frame is not null)
            {
                int highRows = Math.Max(rows, _frame.Capacity);
                int highScores = Math.Max(scores, _frame.ScoreCapacity);
                ulong fixedBytes = _device.OwnedResources.Bytes - _frame.AllocatedBytes;
                if (fixedBytes <= _maximumBytes &&
                    Frame.Required(Config, highRows, highScores, true) <= _maximumBytes - fixedBytes)
                {
                    capacity = highRows;
                    scores = highScores;
                }
            }
            // Only one retained frame. Drain before freeing/replacing its buffers.
            _device.Synchronize();
            ReleaseWorkspace();
            _frame=new Frame(this,capacity,scores);WorkspaceGeneration++;
        }
        _frame.SetShape(rows, longest, requestedScores);
        return _frame;
    }

    // Model the same conservative frame reservation as the serial GPU path.
    internal static ulong SerialFrameReservation(ModernBertConfig config, int capacity) =>
        Frame.Required(config, capacity, checked(config.HeadCount * capacity * capacity), true);
    private void ReleaseWorkspace()
    {
        Exception? first=null;
        for(var i=_owned.Count-1;i>=_workspaceStart;i--)try{_owned[i].Dispose();}catch(Exception error){first??=error;}
        _owned.RemoveRange(_workspaceStart,_owned.Count-_workspaceStart);_frame=null;
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }
    public FullEncoderGradientResult Backward(int[] ids,int[] markers,MarkerQuestionType type,float[] target,int maximumSeconds=300,CancellationToken cancellationToken=default)
        => BackwardWeighted(ids,markers,type,target,1f,maximumSeconds,cancellationToken);

    /// <summary>Applies one positive loss weight to a normalized example. Both encoder and
    /// head gradients, and the reported loss, carry the same factor before AdamW.</summary>
    public FullEncoderGradientResult BackwardWeighted(int[] ids,int[] markers,MarkerQuestionType type,float[] target,
        float lossWeight,int maximumSeconds=300,CancellationToken cancellationToken=default)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_busy||_poisoned||_pendingBatch)throw new InvalidOperationException("Trainer busy, poisoned or awaiting a batch update.");
        if(!float.IsFinite(lossWeight)||lossWeight<=0||lossWeight>1)throw new ArgumentOutOfRangeException(nameof(lossWeight));
        if(maximumSeconds is <1 or >600)throw new ArgumentOutOfRangeException(nameof(maximumSeconds));
        ValidateExample(ids,markers,type,target);
        return ComputeGradient([new(ids,markers,type,target)],maximumSeconds,cancellationToken,null,isBatch:false,lossWeight:lossWeight);
    }

    /// <summary>Accumulates the mean gradient of 1–64 complete examples without padding.
    /// Loss is the per-example mean. Token and candidate counts are totals. Call ApplyAdamW once
    /// after success. A failed or cancelled accumulation cannot be committed or checkpointed.</summary>
    public FullEncoderGradientResult BackwardBatch(FullEncoderExample[] examples,int maximumSeconds=600,
        CancellationToken cancellationToken=default,Action<int,int>? progress=null)
        => StartBatch(examples,null,maximumSeconds,cancellationToken,progress);

    /// <summary>Accumulate sum(weight[i] * loss[i]) / example count. The weight scales both
    /// gradient branches. Weights are finite, positive, and at most 64 for a batch of up to 64.</summary>
    public FullEncoderGradientResult BackwardWeightedBatch(FullEncoderExample[] examples,float[] lossWeights,
        int maximumSeconds=600,CancellationToken cancellationToken=default,Action<int,int>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(lossWeights);
        return StartBatch(examples,lossWeights,maximumSeconds,cancellationToken,progress);
    }

    /// <summary>Invalidate a completed diagnostic batch without changing weights, moments or update counters.
    /// The next backward pass clears each gradient buffer before it accumulates any samples.</summary>
    public void DiscardBatchGradient()
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_busy||_poisoned||!_pendingBatch||!_hasGradient)
            throw new InvalidOperationException("A completed unapplied batch is required.");
        _hasGradient=false;
        _pendingBatch=false;
        _activeMask=0;
        _discarded=true;
    }

    private FullEncoderGradientResult StartBatch(FullEncoderExample[] examples,float[]? lossWeights,
        int maximumSeconds,CancellationToken cancellationToken,Action<int,int>? progress)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(_busy||_poisoned||_hasGradient)throw new InvalidOperationException("Batch accumulation requires a clean trainer.");
        ArgumentNullException.ThrowIfNull(examples);
        if(examples.Length is <1 or >64)throw new ArgumentOutOfRangeException(nameof(examples));
        if(maximumSeconds is <1 or >3600)throw new ArgumentOutOfRangeException(nameof(maximumSeconds));
        if(lossWeights is not null)
        {
            if(lossWeights.Length!=examples.Length)throw new ArgumentException("One weight per batch example required.",nameof(lossWeights));
            lossWeights=(float[])lossWeights.Clone();
            if(lossWeights.Any(w=>!float.IsFinite(w)||w/examples.Length<=0||w>64))
                throw new ArgumentOutOfRangeException(nameof(lossWeights));
        }
        return ComputeGradient(examples,maximumSeconds,cancellationToken,progress,isBatch:true,batchWeights:lossWeights);
    }

    private void ValidateExample(int[] ids,int[] markers,MarkerQuestionType type,float[] target)
    {
        if(ids.Length is <2 or >8192||ids.Length>Config.MaxTokens||ids.Any(i=>i<0||i>=Config.VocabularySize)||markers.Length is <2 or >32||markers.Distinct().Count()!=markers.Length||markers.Any(i=>i<0||i>=ids.Length)||
            (uint)type>2||(type==MarkerQuestionType.Boolean&&markers.Length!=2)||(type==MarkerQuestionType.Score&&markers.Length>10)||target.Length!=markers.Length||target.Any(v=>!float.IsFinite(v)||v<0)||Math.Abs(target.Sum()-1)>1e-5)throw new ArgumentException("Bounded full sequence, unique markers and normalized target required.");
    }

    private FullEncoderGradientResult ComputeGradient(FullEncoderExample[] examples,int maximumSeconds,
        CancellationToken cancellationToken,Action<int,int>? progress,bool isBatch,float lossWeight=1f,float[]? batchWeights=null)
    {
        _busy=true;_hasGradient=false;var watch=Stopwatch.StartNew();using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);lifetime.CancelAfter(TimeSpan.FromSeconds(maximumSeconds));var token=lifetime.Token;
        try
        {
            Check(token,watch,maximumSeconds);
            // Every parameter-gradient kernel adds into its destination. Clear just once.
            foreach(var p in _parameters){Check(token,watch,maximumSeconds);_backward.Run(EncoderBackwardKernel.Clear,p.Info.Elements,[K.View(p.Gradient),K.Int(p.Info.Elements)]);}
            if (_experiment is not null)
            {
                if (_experiment.StageMomentsFrom > 0 && examples.Any(e => e?.Ids?.Length >= _experiment.StageMomentsFrom))
                    return WithStagedMoments(examples,batchWeights,lossWeight,maximumSeconds,token,watch,isBatch,progress);
                return ComputePacked(examples, batchWeights, lossWeight, maximumSeconds, token, watch, isBatch, progress);
            }
            double loss=0;
            int tokens=0,candidates=0,activeMask=0;
            for(var index=0;index<examples.Length;index++)
            {
                Check(token,watch,maximumSeconds);
                var example=examples[index]??throw new ArgumentException("Missing batch example.",nameof(examples));
                if(isBatch)ValidateExample(example.Ids,example.Markers,example.Type,example.Target);
                var weight=batchWeights?[index]??lossWeight;
                loss+=weight*Accumulate(example,weight/examples.Length,token,watch,maximumSeconds);
                activeMask|=1<<(int)example.Type;
                tokens+=example.Ids.Length;
                candidates+=example.Markers.Length;
                progress?.Invoke(index+1,examples.Length);
            }
            Check(token,watch,maximumSeconds);
            _hasGradient=true;
            _discarded=false;
            _pendingBatch=isBatch;
            _activeMask=activeMask;
            return new(loss/examples.Length,tokens,candidates,_updates,CudaEncoderBackwardKernels.SourceSha256,CudaEncoderBackwardKernels.ManifestSha256);
        }
        catch{_poisoned=true;throw;}
        finally{_busy=false;}
    }

    private double Accumulate(FullEncoderExample example,float gradientScale,CancellationToken token,Stopwatch watch,int maximumSeconds)
    {
            var (ids,markers,type,target)=example;
            var f=Workspace(ids.Length);_device.CopyToDevice(f.Ids,ids);_device.CopyToDevice(f.Markers,markers);_device.CopyToDevice(f.Target,target);
            var unique=ids.Distinct().Order().ToArray();_device.CopyToDevice(f.Unique,unique);
            _forward.Embedding(f.Ids,_embedding.Weight,f.Raw,f.Rows,Config.HiddenSize);_forward.Norm(f.Raw,_embeddingNorm.Weight,null,f.Boundaries[0],f.Rows,Config.HiddenSize,Config.NormEpsilon);
            ForwardLayers(f,token,watch,maximumSeconds);
            _forward.Norm(f.Boundaries[^1],_finalNorm.Weight,null,f.Final,f.Rows,Config.HiddenSize,Config.NormEpsilon);
            _backward.Run(EncoderBackwardKernel.MarkerLoss,1,[K.View(f.Final),K.View(f.Markers),K.View(_head.Weight),K.View(f.Target),K.View(f.Delta),K.View(f.Loss),K.Int(markers.Length),K.Int(Config.HiddenSize),K.Int((int)type)]);
            var loss=new float[1];_device.CopyFromDevice(loss,f.Loss);if(!float.IsFinite(loss[0])||loss[0]<-1e-5f)throw new ArithmeticException("Invalid GPU soft-label loss.");
            var delta=f.Delta;
            if(gradientScale!=1f)
            {
                // Scale dLoss/dLogits before BOTH gradient branches. Reuse the now-dead
                // loss/target buffers for the scalar and the [candidates,1] GPU result.
                ReadOnlySpan<float> scale=[gradientScale];
                _device.CopyToDevice(f.Loss,scale);
                _forward.Linear(f.Delta,f.Loss,f.Target,markers.Length,1,1);
                delta=f.Target;
            }
            _backward.Run(EncoderBackwardKernel.MarkerInput,f.Rows*Config.HiddenSize,[K.View(f.Markers),K.View(_head.Weight),K.View(delta),K.View(f.DY),K.Int(f.Rows),K.Int(markers.Length),K.Int(Config.HiddenSize),K.Int((int)type)]);
            _backward.Run(EncoderBackwardKernel.MarkerWeight,Config.HiddenSize,[K.View(f.Final),K.View(f.Markers),K.View(delta),K.View(_head.Gradient),K.Int(markers.Length),K.Int(Config.HiddenSize),K.Int((int)type)]);
            Reverse(f,unique.Length,token,watch,maximumSeconds);
            _device.Synchronize();Check(token,watch,maximumSeconds);
            return Math.Max(0,loss[0]);
    }

    private void Reverse(Frame f,int uniqueCount,CancellationToken token,Stopwatch watch,int maximumSeconds,
        ReadOnlySpan<ReductionSlice> slices = default)
    {
            NormGradient(f.Boundaries[^1],_finalNorm,f.DY,f.DX,f,slices,token);Copy(f.DX,f.DY,f.Rows*Config.HiddenSize);
            for(var i=_layers.Length-1;i>=0;i--)
            {
                int completed=_layers.Length-1-i;
                BeginLayer(completed,token,watch,maximumSeconds);
                bool saved = f.SelectLayer(i);
                if (_experiment is null || !saved)
                {
                    LayerForward(i,f.Boundaries[i],f,token,replayForBackward:true);
                    ReplayedLayers++;
                }
                var l=_layers[i];var h=Config.HiddenSize;var n=f.Rows;
                DenseGradient(f.Activated,l.Down,f.DY,f.DActivated,n,Config.IntermediateSize,h,slices,token);
                _backward.Run(EncoderBackwardKernel.GatedGelu,n*Config.IntermediateSize,[K.View(f.Up),K.View(f.DActivated),K.View(f.DUp),K.Int(n),K.Int(Config.IntermediateSize)]);
                DenseGradient(f.Norm2,l.Up,f.DUp,f.DNorm,n,h,2*Config.IntermediateSize,slices,token);
                NormGradient(f.Post,l.MlpNorm,f.DNorm,f.DX,f,slices,token);_forward.Add(f.DY,f.DX,n*h); // residual through MLP
                DenseGradient(f.Context,l.Output,f.DY,f.DContext,n,h,h,slices,token);
                if (_experiment is not null)
                {
                    int heads = Config.HeadCount;
                    bool global = i % Config.GlobalAttentionEvery == 0;
                    _backward.SegmentBackward(f.Q,f.K,f.V,f.P,f.DContext,f.DP,f.DQ,f.DK,f.DV,
                        f.Bounds!,n,heads,h/heads,f.Longest,global ? 0 : Config.LocalAttention/2,
                        _experiment.GlobalHeadChunk,_forward,token);
                    _backward.SegmentRope(f.DQ,f.DK,f.Bounds!,n,heads,h/heads,
                        global ? Config.GlobalRopeTheta : Config.LocalRopeTheta,inverse:true);
                }
                else
                {
                    _backward.Run(EncoderBackwardKernel.ContextProbability,Config.HeadCount*n*n,[K.View(f.DContext),K.View(f.V),K.View(f.DP),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                    _backward.Run(EncoderBackwardKernel.ContextValue,n*h,[K.View(f.P),K.View(f.DContext),K.View(f.DV),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                    _backward.Run(EncoderBackwardKernel.Softmax,Config.HeadCount*n,[K.View(f.P),K.View(f.DP),K.Int(Config.HeadCount*n),K.Int(n)]);
                    _backward.Run(EncoderBackwardKernel.AttentionQuery,n*h,[K.View(f.DP),K.View(f.K),K.View(f.DQ),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                    _backward.Run(EncoderBackwardKernel.AttentionKey,n*h,[K.View(f.DP),K.View(f.Q),K.View(f.DK),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                    _backward.Run(EncoderBackwardKernel.Rope,n*h/2,[K.View(f.DQ),K.View(f.DK),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount),K.Float(i%Config.GlobalAttentionEvery==0?Config.GlobalRopeTheta:Config.LocalRopeTheta)]);
                }
                _backward.Run(EncoderBackwardKernel.Join,n*h,[K.View(f.DQ),K.View(f.DK),K.View(f.DV),K.View(f.DQkv),K.Int(n),K.Int(h)]);
                DenseGradient(f.Norm,l.Qkv,f.DQkv,f.DNorm,n,h,3*h,slices,token);
                if(l.Norm is null)Copy(f.DNorm,f.DX,n*h);else NormGradient(f.Boundaries[i],l.Norm,f.DNorm,f.DX,f,slices,token);
                _forward.Add(f.DY,f.DX,n*h); // residual through attention
                EndLayer(completed+1,token,watch,maximumSeconds,reverse:true);
            }
            NormGradient(f.Raw,_embeddingNorm,f.DY,f.DX,f,slices,token);
            if (slices.IsEmpty)
                _backward.Run(EncoderBackwardKernel.Embedding,uniqueCount*Config.HiddenSize,[K.View(f.Ids),K.View(f.Unique),K.View(f.DX),K.View(_embedding.Gradient),K.Int(f.Rows),K.Int(uniqueCount),K.Int(Config.HiddenSize)]);
            else foreach (var slice in slices)
            {
                CheckDeadline(token, watch, maximumSeconds);
                int hidden = Config.HiddenSize;
                _backward.Run(EncoderBackwardKernel.Embedding, checked(slice.UniqueCount * hidden),
                    [K.IntSlice(f.Ids, slice.First, slice.Rows), K.IntSlice(f.Unique, slice.UniqueStart, slice.UniqueCount),
                     K.FloatSlice(f.DX, checked(slice.First * hidden), checked(slice.Rows * hidden)), K.View(_embedding.Gradient),
                     K.Int(slice.Rows), K.Int(slice.UniqueCount), K.Int(hidden)]);
            }
    }
    public void ApplyAdamW(float encoderRate,float headRate,float weightDecay=0.01f,CancellationToken cancellationToken=default)
        => ApplyUpdate(encoderRate,headRate,headRate,weightDecay,cancellationToken,activeOnly:false);

    /// <summary>Update the shared encoder and only the head rows represented in the gradient.
    /// Weight decay, moment evolution and bias correction all use the same task clock.</summary>
    public void ApplyActiveAdamW(float encoderRate,float headRate,float weightDecay=0.01f,CancellationToken cancellationToken=default)
        => ApplyUpdate(encoderRate,headRate,headRate,weightDecay,cancellationToken,activeOnly:true);

    /// <summary>Set a separate AdamW learning rate for the Boolean row. Choice and Score
    /// retain the shared head rate. Callers must bind both rates to the training plan on resume.</summary>
    public void ApplyActiveAdamW(float encoderLearningRate,float headLearningRate,float booleanLearningRate,
        float weightDecay,CancellationToken cancellationToken)
        => ApplyUpdate(encoderLearningRate,headLearningRate,booleanLearningRate,weightDecay,cancellationToken,activeOnly:true);

    private void ApplyUpdate(float encoderRate,float headRate,float booleanLearningRate,float weightDecay,CancellationToken cancellationToken,bool activeOnly)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_busy||_poisoned||!_hasGradient)throw new InvalidOperationException("A successful fresh gradient is required.");
        if(_activeOnly.HasValue&&_activeOnly.Value!=activeOnly)throw new InvalidOperationException("Changing AdamW clock policy requires a new optimizer.");
        if(!float.IsFinite(encoderRate)||encoderRate<=0||encoderRate>0.01f||!float.IsFinite(headRate)||headRate<=0||headRate>0.1f||!float.IsFinite(weightDecay)||weightDecay<0||weightDecay>1)throw new ArgumentOutOfRangeException(nameof(encoderRate));
        if(!float.IsFinite(booleanLearningRate)||booleanLearningRate<=0||booleanLearningRate>0.1f)
            throw new ArgumentOutOfRangeException(nameof(booleanLearningRate));
        var next=FullEncoderUpdateLimit.Next(_updates);
        var nextHeads=activeOnly?CompletedHeadUpdates.Advance(_activeMask):new HeadUpdateCounts(next,next,next);
        _busy=true;using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromSeconds(300));var watch=Stopwatch.StartNew();
        try
        {
            _backward.Run(EncoderBackwardKernel.Clear,1,[K.View(_finiteStatus),K.Int(1)]);
            foreach(var p in _parameters)
            {
                Check(deadline.Token,watch,300);
                if(!_optimized)RequireFiniteReference(p.Gradient,p.Info.Elements);
                if(activeOnly&&p.Info.IsHead)
                {
                    for(var row=0;row<3;row++)
                    {
                        if((_activeMask&(1<<row))==0)continue;
                        Check(deadline.Token,watch,300);
                        var type=(MarkerQuestionType)row;
                        var rate=type==MarkerQuestionType.Boolean?booleanLearningRate:headRate;
                        ApplyTensor(p,row*Config.HiddenSize,Config.HiddenSize,nextHeads.For(type),rate,weightDecay);
                    }
                }
                else ApplyTensor(p,0,p.Info.Elements,next,p.Info.IsHead?headRate:encoderRate,p.Info.WeightDecay?weightDecay:0);
                if(!_optimized)
                {
                    RequireFiniteReference(p.Weight,p.Info.Elements);RequireFiniteReference(p.First,p.Info.Elements);RequireFiniteReference(p.Second,p.Info.Elements);
                }
            }
            if(_optimized)
            {
                Span<float> status=stackalloc float[1];_device.CopyFromDevice(status,_finiteStatus);
                if(BitConverter.SingleToInt32Bits(status[0])!=0)throw new ArithmeticException("Non-finite gradient, parameter or optimizer state; abort without publishing partial update.");
            }
            Check(deadline.Token,watch,300);
            _updates=next;CompletedHeadUpdates=nextHeads;_activeOnly=activeOnly;
            _hasGradient=false;_pendingBatch=false;_activeMask=0;
        }
        catch{_poisoned=true;throw;}
        finally{_busy=false;}
    }
    private void ApplyTensor(Parameter p,int offset,int count,long step,float rate,float decay)
    {
        ReadOnlySpan<K> args =
        [
            K.FloatSlice(p.Weight,offset,count),K.FloatSlice(p.Gradient,offset,count),
            K.FloatSlice(p.First,offset,count),K.FloatSlice(p.Second,offset,count),
            K.Int(count),K.Float(rate),K.Float(0.9f),K.Float(0.999f),
            K.Float((float)(1-Math.Pow(0.9,step))),K.Float((float)(1-Math.Pow(0.999,step))),
            K.Float(1e-8f),K.Float(decay),K.View(_finiteStatus)
        ];
        if(_optimized)_backward.Run(EncoderBackwardKernel.AdamWChecked,count,args);
        else _backward.Run(EncoderBackwardKernel.AdamW,count,args[..^1]);
    }
    private void RequireFiniteReference(CudaDeviceBuffer data,int count)
    {
        var blocks=(count+4095)/4096;_backward.Run(EncoderBackwardKernel.Finite,blocks,[K.View(data),K.View(_finiteStatus),K.Int(count)]);
        var status=new float[blocks];_device.CopyFromDevice(status,_finiteStatus);
        if(status.Any(v=>BitConverter.SingleToInt32Bits(v)!=1))throw new ArithmeticException("Reference non-finite tensor.");
    }
    public float[] ReadParameter(string name,bool gradient=false)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_busy||_poisoned||(_pendingBatch&&!gradient)||(_discarded&&gradient))throw new InvalidOperationException("Unavailable trainer state.");
        var p=_parameters.Single(p=>p.Info.Name==name);var result=new float[p.Info.Elements];_device.CopyFromDevice(result,gradient?p.Gradient:p.Weight);return result;
    }
    public float[] ReadState(string name,FullEncoderStateKind kind)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_busy||_poisoned||_hasGradient)throw new InvalidOperationException("Unavailable or uncommitted trainer state.");
        var p=_parameters.Single(p=>p.Info.Name==name);var result=new float[p.Info.Elements];
        _device.CopyFromDevice(result,kind switch{FullEncoderStateKind.Weight=>p.Weight,FullEncoderStateKind.FirstMoment=>p.First,FullEncoderStateKind.SecondMoment=>p.Second,_=>throw new ArgumentOutOfRangeException(nameof(kind))});return result;
    }
    public void RestoreState(long completedUpdates,Func<FullEncoderParameter,FullEncoderStateKind,float[]> reader,CancellationToken cancellationToken=default)
        => Restore(completedUpdates,new(completedUpdates,completedUpdates,completedUpdates),reader,cancellationToken,activeOnly:false);

    public void RestoreActiveState(long completedUpdates,HeadUpdateCounts headUpdates,
        Func<FullEncoderParameter,FullEncoderStateKind,float[]> reader,CancellationToken cancellationToken=default)
        => Restore(completedUpdates,headUpdates,reader,cancellationToken,activeOnly:true);

    private void Restore(long completedUpdates,HeadUpdateCounts headUpdates,Func<FullEncoderParameter,FullEncoderStateKind,float[]> reader,
        CancellationToken cancellationToken,bool activeOnly)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);ArgumentNullException.ThrowIfNull(reader);
        if(_busy||_poisoned||_updates!=0||_hasGradient)throw new InvalidOperationException("Restore requires a pristine trainer and a bounded update count.");
        headUpdates.Validate(completedUpdates);
        _busy=true;using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromSeconds(600));var watch=Stopwatch.StartNew();
        try
        {
            foreach(var p in _parameters)
            {
                foreach(var kind in new[]{FullEncoderStateKind.Weight,FullEncoderStateKind.FirstMoment,FullEncoderStateKind.SecondMoment})
                {
                    Check(deadline.Token,watch,600);var values=reader(p.Info,kind);
                    if(values.Length!=p.Info.Elements||values.Any(v=>!float.IsFinite(v))||(kind==FullEncoderStateKind.SecondMoment&&values.Any(v=>v<0)))throw new InvalidDataException("Optimizer tensor shape or finite-value contract differs.");
                    try{_device.CopyToDevice(kind switch{FullEncoderStateKind.Weight=>p.Weight,FullEncoderStateKind.FirstMoment=>p.First,_=>p.Second},values);}finally{Array.Clear(values);}
                }
            }
            _updates=completedUpdates;CompletedHeadUpdates=headUpdates;_activeOnly=activeOnly;
        }
        catch{_poisoned=true;throw;}
        finally{_busy=false;}
    }
    public FullEncoderPrediction Evaluate(int[] ids,int[] markers,MarkerQuestionType type,float[] target,CancellationToken cancellationToken=default)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);if(_busy||_poisoned||_hasGradient)throw new InvalidOperationException("Evaluate requires a clean trainer with no pending update.");
        if(ids.Length is <2 or >8192||ids.Length>Config.MaxTokens||ids.Any(i=>i<0||i>=Config.VocabularySize)||markers.Length is <2 or >32||markers.Distinct().Count()!=markers.Length||markers.Any(i=>i<0||i>=ids.Length)||(uint)type>2||(type==MarkerQuestionType.Boolean&&markers.Length!=2)||(type==MarkerQuestionType.Score&&markers.Length>10)||target.Length!=markers.Length||target.Any(v=>!float.IsFinite(v)||v<0)||Math.Abs(target.Sum()-1)>1e-5)throw new ArgumentException("Invalid evaluation sequence or target.");
        _busy=true;using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);deadline.CancelAfter(TimeSpan.FromSeconds(300));var watch=Stopwatch.StartNew();
        try
        {
            Check(deadline.Token,watch,300);var f=Workspace(ids.Length);_device.CopyToDevice(f.Ids,ids);_device.CopyToDevice(f.Markers,markers);_device.CopyToDevice(f.Target,target);
            if (_experiment is not null)
            {
                var bounds = new int[2 * f.Rows];
                for (int i = 0; i < f.Rows; i++) bounds[i * 2 + 1] = f.Rows;
                _device.CopyToDevice(f.Bounds!, bounds);
            }
            _forward.Embedding(f.Ids,_embedding.Weight,f.Raw,f.Rows,Config.HiddenSize);_forward.Norm(f.Raw,_embeddingNorm.Weight,null,f.Boundaries[0],f.Rows,Config.HiddenSize,Config.NormEpsilon);
            ForwardLayers(f,deadline.Token,watch,300);
            _forward.Norm(f.Boundaries[^1],_finalNorm.Weight,null,f.Final,f.Rows,Config.HiddenSize,Config.NormEpsilon);
            _backward.Run(EncoderBackwardKernel.MarkerLoss,1,[K.View(f.Final),K.View(f.Markers),K.View(_head.Weight),K.View(f.Target),K.View(f.Delta),K.View(f.Loss),K.Int(markers.Length),K.Int(Config.HiddenSize),K.Int((int)type)]);
            var loss=new float[1];var probabilities=new float[markers.Length];_device.CopyFromDevice(loss,f.Loss);_device.CopyFromDevice(probabilities,f.Delta);
            for(var i=0;i<probabilities.Length;i++)probabilities[i]+=target[i];
            if(!float.IsFinite(loss[0])||loss[0]<-1e-5||probabilities.Any(v=>!float.IsFinite(v)||v<0||v>1)||Math.Abs(probabilities.Sum()-1)>1e-5)throw new ArithmeticException("Non-finite evaluation or invalid distribution.");
            return new(Math.Max(0,loss[0]),probabilities);
        }
        catch{_poisoned=true;throw;}
        finally{_busy=false;}
    }
    public void Dispose()
    {
        if(_disposed)return;if(_busy)throw new InvalidOperationException("Cannot dispose active trainer.");_disposed=true;Exception? first=null;
        try{_device.Synchronize();}catch(Exception error){first=error;}
        for(var i=_owned.Count-1;i>=0;i--)try{_owned[i].Dispose();}catch(Exception error){first??=error;}
        try{_backward?.Dispose();}catch(Exception error){first??=error;}
        try{_forward?.Dispose();}catch(Exception error){first??=error;}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }
    private sealed record Parameter(FullEncoderParameter Info,CudaDeviceBuffer Weight,CudaDeviceBuffer Gradient,CudaDeviceBuffer First,CudaDeviceBuffer Second);
    private sealed record Layer(Parameter? Norm,Parameter Qkv,Parameter Output,Parameter MlpNorm,Parameter Up,Parameter Down);
    // Only values consumed during reverse mode are retained across layers. Other
    // temporaries (including dP and the fused QKV projection) are always shared.
    private sealed record Activations(CudaDeviceBuffer Norm, CudaDeviceBuffer Q, CudaDeviceBuffer K,
        CudaDeviceBuffer V, CudaDeviceBuffer P, CudaDeviceBuffer Context, CudaDeviceBuffer Post,
        CudaDeviceBuffer Norm2, CudaDeviceBuffer Up, CudaDeviceBuffer Activated);

    private sealed class Frame
    {
        internal int Rows, Longest;
        internal readonly int Capacity, ScoreCapacity;
        internal readonly ulong AllocatedBytes;
        internal readonly CudaDeviceBuffer Ids,Unique,Markers,Target,Raw,Qkv,Update,Result,Final,Xhat,DY,DX,
            DNorm,DActivated,DUp,DContext,DP,DV,DQ,DK,DQkv,Delta,Loss;
        internal readonly CudaDeviceBuffer? Bounds, MarkerByRow, Metadata, Scales;
        internal readonly CudaDeviceBuffer[] Boundaries;
        private readonly Activations[] _saved;
        private readonly ActivationLayout _layout;
        private readonly ModernBertConfig _config;
        private readonly CudaDeviceBuffer? _pool;
        private readonly int _poolElements;
        private int _activeSlots;
        private Activations _current;
        internal CudaDeviceBuffer Norm => _current.Norm;
        internal CudaDeviceBuffer Q => _current.Q;
        internal CudaDeviceBuffer K => _current.K;
        internal CudaDeviceBuffer V => _current.V;
        internal CudaDeviceBuffer P => _current.P;
        internal CudaDeviceBuffer Context => _current.Context;
        internal CudaDeviceBuffer Post => _current.Post;
        internal CudaDeviceBuffer Norm2 => _current.Norm2;
        internal CudaDeviceBuffer Up => _current.Up;
        internal CudaDeviceBuffer Activated => _current.Activated;

        internal void SetShape(int rows, int longest, int scores)
        {
            if (Rows == rows && Longest == longest) return;
            Rows = rows;
            Longest = longest;
            if (_pool is null)
            {
                _activeSlots = _layout.Available(rows, scores);
                return;
            }

            // All kernels for the preceding group have been submitted to the
            // same stream. Repartition only the extra storage, never slot zero.
            // The new views stay fixed from the first forward to the last replay.
            _activeSlots = ActivationLayout.PoolSlots(_config, rows, scores, _poolElements);
            int offset = 0;
            CudaDeviceBuffer Take(int elements)
            {
                var view = _pool.SliceFloats(offset, elements);
                offset = checked(offset + elements);
                return view;
            }
            for (int i = 1; i < _activeSlots; i++)
                _saved[i] = AllocateSlot(rows, scores, Take);
            if ((ulong)offset * sizeof(float) != (ulong)(_activeSlots - 1) * ActivationLayout.SlotBytes(_config, rows, scores))
                throw new InvalidOperationException("Activation slot size mismatch.");
        }

        private Activations AllocateSlot(int rows, int scores, Func<int, CudaDeviceBuffer> allocate)
        {
            int h = checked(rows * _config.HiddenSize), m = checked(rows * _config.IntermediateSize);
            return new(allocate(h), allocate(h), allocate(h), allocate(h), allocate(scores),
                allocate(h), allocate(h), allocate(h), allocate(checked(2 * m)), allocate(m));
        }

        // Earlier layers share slot zero. Its last forward writer is also the
        // first retained layer, consumed before replay can overwrite it.
        internal bool SelectLayer(int index)
        {
            int slot = index - (Boundaries.Length - 1 - _activeSlots);
            _current = _saved[Math.Max(0, slot)];
            return slot >= 0;
        }

        internal static ulong Required(ModernBertConfig config, int rows, long scores, bool packed)
        {
            long candidates = packed ? 256 : 32;
            long extra = packed ? 3L * rows + 31 : 0; // bounds, marker map, metadata, scales, seven more losses
            return checked((ulong)(rows * 3L + candidates * 3 + 1 + extra +
                (config.LayerCount + 1L + 26L) * rows * config.HiddenSize +
                6L * rows * config.IntermediateSize + 2L * scores) * 4);
        }

        internal Frame(CudaFullEncoderTrainer owner, int rows, int scores)
        {
            _config = owner.Config;
            Rows = Capacity = rows;
            ScoreCapacity = scores;
            int h = owner.Config.HiddenSize, m = owner.Config.IntermediateSize;
            var experiment = owner._experiment;
            int candidates = experiment is null ? 32 : 256;
            var required = Required(owner.Config, rows, scores, experiment is not null);
            var occupied = owner._device.GetMemorySnapshot().OwnedBytes;
            if (occupied > owner._maximumBytes || required > owner._maximumBytes - occupied)
                throw new DecisionException("full_training_frame_budget","Full reverse frame and retained layer boundaries exceed memory budget.");
            var extraBudget = Math.Min(experiment?.ExtraActivationBytes ?? 0, owner._maximumBytes - occupied - required);
            bool adaptive = experiment is { AdaptiveActivations: true };
            _layout = adaptive ? new(1, 0, 0, 0, 0)
                : ActivationLayout.Create(owner.Config, rows, scores, extraBudget, experiment?.ShortCacheRows ?? 0);
            CudaDeviceBuffer A(int count) => owner.Allocate(count);
            Ids=A(rows);Unique=A(rows);Markers=A(candidates);Target=A(candidates);Raw=A(rows*h);
            Qkv=A(rows*3*h);Update=A(rows*h);Result=A(rows*h);Final=A(rows*h);Xhat=A(rows*h);
            DY=A(rows*h);DX=A(rows*h);DNorm=A(rows*h);DActivated=A(rows*m);DUp=A(rows*2*m);
            DContext=A(rows*h);DP=A(scores);DV=A(rows*h);DQ=A(rows*h);DK=A(rows*h);DQkv=A(rows*3*h);
            Delta=A(candidates);Loss=A(experiment is null ? 1 : 8);
            if (experiment is not null)
            {
                Bounds=A(rows*2);MarkerByRow=A(rows);Metadata=A(16);Scales=A(8);
            }
            if (adaptive)
            {
                _poolElements = ActivationLayout.PoolElements(_config, rows, scores, extraBudget);
                if (_poolElements > 0) _pool = A(_poolElements);
            }
            _saved = new Activations[adaptive ? _config.LayerCount : _layout.Count];
            for (int i = 0; i < _layout.Count; i++)
            {
                int n = i < _layout.FullSlots ? rows : _layout.ShortRows;
                int p = i < _layout.FullSlots ? scores : _layout.ShortScores;
                _saved[i] = AllocateSlot(n, p, A);
            }
            _current = _saved[0];
            Boundaries=new CudaDeviceBuffer[owner.Config.LayerCount+1];
            for(var i=0;i<Boundaries.Length;i++)Boundaries[i]=A(rows*h);
            AllocatedBytes = owner._device.OwnedResources.Bytes - occupied;
        }
    }
}
