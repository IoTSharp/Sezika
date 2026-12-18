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
public sealed class CudaFullEncoderTrainer : IDisposable
{
    public static string BackwardManifestSha256=>CudaEncoderBackwardKernels.ManifestSha256;
    private readonly CudaDevice _device;
    private readonly CudaKernels _forward;
    private readonly CudaEncoderBackwardKernels _backward;
    private readonly List<Parameter> _parameters=new(135);
    private readonly List<CudaDeviceBuffer> _owned=new(550);
    private readonly Layer[] _layers;
    private readonly Parameter _embedding,_embeddingNorm,_finalNorm,_head;
    private readonly CudaDeviceBuffer _finiteStatus;
    private readonly ulong _maximumBytes;
    private readonly bool _optimized;
    private readonly int _synchronizationInterval;
    internal long LayerSynchronizationCount { get; private set; }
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

    private CudaFullEncoderTrainer(CudaDevice device,ModernBertConfig config,ModernBertWeights weights,
        float[]? initialHead,ulong maximumOwnedBytes,CancellationToken cancellationToken,bool optimized,int synchronizationInterval)
    {
        ArgumentNullException.ThrowIfNull(device);ArgumentNullException.ThrowIfNull(config);ArgumentNullException.ThrowIfNull(weights);
        if(synchronizationInterval is not (1 or 4))throw new ArgumentOutOfRangeException(nameof(synchronizationInterval));
        _synchronizationInterval=synchronizationInterval;
        config.Validate();weights.Validate(config);
        if(maximumOwnedBytes is <1048576 or >25769803776)throw new ArgumentOutOfRangeException(nameof(maximumOwnedBytes));
        if(initialHead is not null&&(initialHead.Length!=3*config.HiddenSize||initialHead.Any(v=>!float.IsFinite(v))))throw new ArgumentException("Finite three-row head required.");
        Config=config;_device=device;_maximumBytes=maximumOwnedBytes;_layers=new Layer[config.LayerCount];_optimized=optimized;
        _forward=new CudaKernels(device,cancellationToken,synchronizeEachLaunch:!optimized);
        try
        {
            _backward=new CudaEncoderBackwardKernels(device,cancellationToken,synchronizeEachLaunch:!optimized);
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
    private void EndLayer(int completed,CancellationToken token,Stopwatch watch,int seconds)
    {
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
            LayerForward(i,f.Boundaries[i],f);
            Copy(f.Result,f.Boundaries[i+1],f.Rows*Config.HiddenSize);
            EndLayer(i+1,token,watch,seconds);
        }
    }
    private void Copy(CudaDeviceBuffer x,CudaDeviceBuffer y,int count)=>_backward.Run(EncoderBackwardKernel.Copy,count,[K.View(x),K.View(y),K.Int(count)]);
    private void DenseGradient(CudaDeviceBuffer x,Parameter p,CudaDeviceBuffer dy,CudaDeviceBuffer dx,int rows,int input,int output)
    {
        if(!_optimized)
        {
            _backward.Run(EncoderBackwardKernel.LinearInput,rows*input,[K.View(dy),K.View(p.Weight),K.View(dx),K.Int(rows),K.Int(input),K.Int(output)]);
            _backward.Run(EncoderBackwardKernel.LinearWeight,input*output,[K.View(x),K.View(dy),K.View(p.Gradient),K.Int(rows),K.Int(input),K.Int(output)]);return;
        }
        _backward.Linear(dy,p.Weight,dx,rows,output,input,1);
        _backward.Linear(dy,x,p.Gradient,output,rows,input,2);
    }
    private void Linear(CudaDeviceBuffer x,CudaDeviceBuffer weights,CudaDeviceBuffer output,int rows,int shared,int columns)
    {
        if(_optimized)_backward.Linear(x,weights,output,rows,shared,columns,0);
        else _forward.Linear(x,weights,output,rows,shared,columns);
    }
    private void NormGradient(CudaDeviceBuffer x,Parameter p,CudaDeviceBuffer dy,CudaDeviceBuffer dx,Frame f)
    {
        _backward.Run(EncoderBackwardKernel.NormInput,f.Rows,[K.View(x),K.View(p.Weight),K.View(dy),K.View(dx),K.View(f.Xhat),K.Int(f.Rows),K.Int(Config.HiddenSize),K.Float(Config.NormEpsilon)]);
        _backward.Run(EncoderBackwardKernel.NormWeight,Config.HiddenSize,[K.View(f.Xhat),K.View(dy),K.View(p.Gradient),K.Int(f.Rows),K.Int(Config.HiddenSize)]);
    }
    private void LayerForward(int index,CudaDeviceBuffer x,Frame f,bool replayForBackward=false)
    {
        var h=Config.HiddenSize;var n=f.Rows;var l=_layers[index];var global=index%Config.GlobalAttentionEvery==0;
        if(l.Norm is null)Copy(x,f.Norm,n*h);else _forward.Norm(x,l.Norm.Weight,null,f.Norm,n,h,Config.NormEpsilon);
        Linear(f.Norm,l.Qkv.Weight,f.Qkv,n,h,3*h);_forward.SplitQkv(f.Qkv,f.Q,f.K,f.V,n,h);
        _forward.Rope(f.Q,f.K,n,Config.HeadCount,h/Config.HeadCount,global?Config.GlobalRopeTheta:Config.LocalRopeTheta);
        _forward.AttentionScores(f.Q,f.K,f.P,n,Config.HeadCount,h/Config.HeadCount,global?0:Config.LocalAttention/2);
        _forward.Softmax(f.P,n*Config.HeadCount,n);_forward.AttentionContext(f.P,f.V,f.Context,n,Config.HeadCount,h/Config.HeadCount);
        Linear(f.Context,l.Output.Weight,f.Update,n,h,h);Copy(x,f.Post,n*h);_forward.Add(f.Post,f.Update,n*h);
        _forward.Norm(f.Post,l.MlpNorm.Weight,null,f.Norm2,n,h,Config.NormEpsilon);
        Linear(f.Norm2,l.Up.Weight,f.Up,n,h,2*Config.IntermediateSize);_forward.GatedGelu(f.Up,f.Activated,n,Config.IntermediateSize);
        // The down-projection gradient consumes Activated and DY. Its output and
        // the residual are already represented by the saved next-layer boundary.
        if(_optimized&&replayForBackward)return;
        Linear(f.Activated,l.Down.Weight,f.Update,n,Config.IntermediateSize,h);Copy(f.Post,f.Result,n*h);_forward.Add(f.Result,f.Update,n*h);
    }
    private Frame Workspace(int rows)
    {
        if(_frame is null||rows>_frame.Capacity)
        {
            // Only one retained frame. Drain before freeing/replacing its buffers.
            _device.Synchronize();
            ReleaseWorkspace();
            _frame=new Frame(this,rows,32);WorkspaceGeneration++;
        }
        _frame.Rows=rows;return _frame;
    }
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
            NormGradient(f.Boundaries[^1],_finalNorm,f.DY,f.DX,f);Copy(f.DX,f.DY,f.Rows*Config.HiddenSize);
            for(var i=_layers.Length-1;i>=0;i--)
            {
                int completed=_layers.Length-1-i;
                BeginLayer(completed,token,watch,maximumSeconds);
                LayerForward(i,f.Boundaries[i],f,replayForBackward:true);var l=_layers[i];var h=Config.HiddenSize;var n=f.Rows;
                DenseGradient(f.Activated,l.Down,f.DY,f.DActivated,n,Config.IntermediateSize,h);
                _backward.Run(EncoderBackwardKernel.GatedGelu,n*Config.IntermediateSize,[K.View(f.Up),K.View(f.DActivated),K.View(f.DUp),K.Int(n),K.Int(Config.IntermediateSize)]);
                DenseGradient(f.Norm2,l.Up,f.DUp,f.DNorm,n,h,2*Config.IntermediateSize);
                NormGradient(f.Post,l.MlpNorm,f.DNorm,f.DX,f);_forward.Add(f.DY,f.DX,n*h); // residual through MLP
                DenseGradient(f.Context,l.Output,f.DY,f.DContext,n,h,h);
                _backward.Run(EncoderBackwardKernel.ContextProbability,Config.HeadCount*n*n,[K.View(f.DContext),K.View(f.V),K.View(f.DP),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                _backward.Run(EncoderBackwardKernel.ContextValue,n*h,[K.View(f.P),K.View(f.DContext),K.View(f.DV),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                _backward.Run(EncoderBackwardKernel.Softmax,Config.HeadCount*n,[K.View(f.P),K.View(f.DP),K.Int(Config.HeadCount*n),K.Int(n)]);
                _backward.Run(EncoderBackwardKernel.AttentionQuery,n*h,[K.View(f.DP),K.View(f.K),K.View(f.DQ),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                _backward.Run(EncoderBackwardKernel.AttentionKey,n*h,[K.View(f.DP),K.View(f.Q),K.View(f.DK),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount)]);
                _backward.Run(EncoderBackwardKernel.Rope,n*h/2,[K.View(f.DQ),K.View(f.DK),K.Int(n),K.Int(Config.HeadCount),K.Int(h/Config.HeadCount),K.Float(i%Config.GlobalAttentionEvery==0?Config.GlobalRopeTheta:Config.LocalRopeTheta)]);
                _backward.Run(EncoderBackwardKernel.Join,n*h,[K.View(f.DQ),K.View(f.DK),K.View(f.DV),K.View(f.DQkv),K.Int(n),K.Int(h)]);
                DenseGradient(f.Norm,l.Qkv,f.DQkv,f.DNorm,n,h,3*h);
                if(l.Norm is null)Copy(f.DNorm,f.DX,n*h);else NormGradient(f.Boundaries[i],l.Norm,f.DNorm,f.DX,f);
                _forward.Add(f.DY,f.DX,n*h); // residual through attention
                EndLayer(completed+1,token,watch,maximumSeconds);
            }
            NormGradient(f.Raw,_embeddingNorm,f.DY,f.DX,f);
            _backward.Run(EncoderBackwardKernel.Embedding,unique.Length*Config.HiddenSize,[K.View(f.Ids),K.View(f.Unique),K.View(f.DX),K.View(_embedding.Gradient),K.Int(f.Rows),K.Int(unique.Length),K.Int(Config.HiddenSize)]);
            _device.Synchronize();Check(token,watch,maximumSeconds);
            return Math.Max(0,loss[0]);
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
    private sealed class Frame
    {
        internal int Rows;
        internal readonly int Capacity;
        internal readonly CudaDeviceBuffer Ids,Unique,Markers,Target,Raw,Norm,Qkv,Q,K,V,P,Context,Update,Post,Norm2,Up,Activated,Result,Final,Xhat,DY,DX,DNorm,DActivated,DUp,DContext,DP,DV,DQ,DK,DQkv,Delta,Loss;
        internal readonly CudaDeviceBuffer[] Boundaries;
        internal Frame(CudaFullEncoderTrainer owner,int rows,int candidates)
        {
            Rows=Capacity=rows;var h=owner.Config.HiddenSize;var m=owner.Config.IntermediateSize;
            // Complete frame admission before its first allocation.
            var required=checked((ulong)(rows*3+candidates*3+1+(owner.Config.LayerCount+1L)*rows*h+26L*rows*h+6L*rows*m+2L*owner.Config.HeadCount*rows*rows)*4);
            var occupied=owner._device.GetMemorySnapshot().OwnedBytes;if(occupied>owner._maximumBytes||required>owner._maximumBytes-occupied)throw new DecisionException("full_training_frame_budget","Full reverse frame and retained layer boundaries exceed memory budget.");
            CudaDeviceBuffer A(int count)=>owner.Allocate(count);
            Ids=A(rows);Unique=A(rows);Markers=A(candidates);Target=A(candidates);Raw=A(rows*h);Norm=A(rows*h);Qkv=A(rows*3*h);Q=A(rows*h);K=A(rows*h);V=A(rows*h);P=A(checked(owner.Config.HeadCount*rows*rows));Context=A(rows*h);Update=A(rows*h);Post=A(rows*h);Norm2=A(rows*h);Up=A(rows*2*m);Activated=A(rows*m);Result=A(rows*h);Final=A(rows*h);Xhat=A(rows*h);
            DY=A(rows*h);DX=A(rows*h);DNorm=A(rows*h);DActivated=A(rows*m);DUp=A(rows*2*m);DContext=A(rows*h);DP=A(checked(owner.Config.HeadCount*rows*rows));DV=A(rows*h);DQ=A(rows*h);DK=A(rows*h);DQkv=A(rows*3*h);Delta=A(candidates);Loss=A(1);
            Boundaries=new CudaDeviceBuffer[owner.Config.LayerCount+1];for(var i=0;i<Boundaries.Length;i++)Boundaries[i]=A(rows*h);
        }
    }
}
