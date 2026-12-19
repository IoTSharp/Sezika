using System.Runtime.ExceptionServices;
using K = Sezika.Cuda.CudaKernels.KernelArg;

namespace Sezika.Cuda;

internal enum EncoderBackwardKernel
{
    Clear, Copy, LinearInput, LinearWeight, NormInput, NormWeight, GatedGelu, ContextProbability, ContextValue,
    Softmax, AttentionQuery, AttentionKey, Rope, Join, Embedding, MarkerLoss, MarkerInput, MarkerWeight,
    AdamW, Finite, TiledLinear, AdamWChecked,
    // Only load the extension for explicitly opted-in diagnostics.
    RegisterLinear, RegisterLinearHalf, SegmentRope, SegmentScores, SegmentContext,
    GlobalScoresTile, GlobalContextTile, PackedLoss, PackedInput, PackedWeight, Count
}

internal sealed partial class CudaEncoderBackwardKernels : IDisposable
{
    private readonly CudaDevice _device;
    private readonly List<CudaModuleHandle> _modules = new(22);
    private readonly IntPtr[] _functions;
    private readonly bool _synchronizeEachLaunch;
    private bool _disposed;
    internal const string SourceSha256 = GeneratedEncoderBackward.SourceSha256;
    internal const string ManifestSha256 = GeneratedEncoderBackward.ManifestSha256;

    internal CudaEncoderBackwardKernels(CudaDevice device, CancellationToken token, bool synchronizeEachLaunch = true,
        bool performance = false)
    {
        _device=device;
        _functions = new IntPtr[(int)(performance ? EncoderBackwardKernel.Count : EncoderBackwardKernel.RegisterLinear)];
        _synchronizeEachLaunch=synchronizeEachLaunch;
        try
        {
            for(var i=0;i<_functions.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                var kernel=(EncoderBackwardKernel)i;
                var module=device.LoadModule(Image(kernel));_modules.Add(module);
                _functions[i]=device.GetFunction(module,"Kernel_"+Name(kernel));
            }
        }
        catch { Dispose(); throw; }
    }
    private static string Name(EncoderBackwardKernel kernel) => kernel switch
    {
        EncoderBackwardKernel.RegisterLinear => nameof(EncoderBackwardKernel.RegisterLinear),
        EncoderBackwardKernel.RegisterLinearHalf => nameof(EncoderBackwardKernel.RegisterLinearHalf),
        EncoderBackwardKernel.SegmentRope => nameof(EncoderBackwardKernel.SegmentRope),
        EncoderBackwardKernel.SegmentScores => nameof(EncoderBackwardKernel.SegmentScores),
        EncoderBackwardKernel.SegmentContext => nameof(EncoderBackwardKernel.SegmentContext),
        EncoderBackwardKernel.GlobalScoresTile => nameof(EncoderBackwardKernel.GlobalScoresTile),
        EncoderBackwardKernel.GlobalContextTile => nameof(EncoderBackwardKernel.GlobalContextTile),
        EncoderBackwardKernel.PackedLoss => nameof(EncoderBackwardKernel.PackedLoss),
        EncoderBackwardKernel.PackedInput => nameof(EncoderBackwardKernel.PackedInput),
        EncoderBackwardKernel.PackedWeight => nameof(EncoderBackwardKernel.PackedWeight),
        EncoderBackwardKernel.Clear=>"Clear",EncoderBackwardKernel.Copy=>"Copy",EncoderBackwardKernel.LinearInput=>"LinearInput",
        EncoderBackwardKernel.LinearWeight=>"LinearWeight",EncoderBackwardKernel.NormInput=>"NormInput",EncoderBackwardKernel.NormWeight=>"NormWeight",
        EncoderBackwardKernel.GatedGelu=>"GatedGelu",EncoderBackwardKernel.ContextProbability=>"ContextProbability",EncoderBackwardKernel.ContextValue=>"ContextValue",
        EncoderBackwardKernel.Softmax=>"Softmax",EncoderBackwardKernel.AttentionQuery=>"AttentionQuery",EncoderBackwardKernel.AttentionKey=>"AttentionKey",
        EncoderBackwardKernel.Rope=>"Rope",EncoderBackwardKernel.Join=>"Join",EncoderBackwardKernel.Embedding=>"Embedding",
        EncoderBackwardKernel.MarkerLoss=>"MarkerLoss",EncoderBackwardKernel.MarkerInput=>"MarkerInput",EncoderBackwardKernel.MarkerWeight=>"MarkerWeight",
        EncoderBackwardKernel.AdamW=>"AdamW",EncoderBackwardKernel.Finite=>"Finite",EncoderBackwardKernel.TiledLinear=>"TiledLinear",EncoderBackwardKernel.AdamWChecked=>"AdamWChecked",_=>throw new ArgumentOutOfRangeException(nameof(kernel))
    };
    private static ReadOnlySpan<byte> Image(EncoderBackwardKernel kernel) => kernel switch
    {
        EncoderBackwardKernel.RegisterLinear => GeneratedPerformance.RegisterLinear,
        EncoderBackwardKernel.RegisterLinearHalf => GeneratedPerformance.RegisterLinearHalf,
        EncoderBackwardKernel.SegmentRope => GeneratedPerformance.SegmentRope,
        EncoderBackwardKernel.SegmentScores => GeneratedPerformance.SegmentScores,
        EncoderBackwardKernel.SegmentContext => GeneratedPerformance.SegmentContext,
        EncoderBackwardKernel.GlobalScoresTile => GeneratedPerformance.GlobalScoresTile,
        EncoderBackwardKernel.GlobalContextTile => GeneratedPerformance.GlobalContextTile,
        EncoderBackwardKernel.PackedLoss => GeneratedPerformance.PackedLoss,
        EncoderBackwardKernel.PackedInput => GeneratedPerformance.PackedInput,
        EncoderBackwardKernel.PackedWeight => GeneratedPerformance.PackedWeight,
        EncoderBackwardKernel.Clear=>GeneratedEncoderBackward.Clear,EncoderBackwardKernel.Copy=>GeneratedEncoderBackward.Copy,
        EncoderBackwardKernel.LinearInput=>GeneratedEncoderBackward.LinearInput,EncoderBackwardKernel.LinearWeight=>GeneratedEncoderBackward.LinearWeight,
        EncoderBackwardKernel.NormInput=>GeneratedEncoderBackward.NormInput,EncoderBackwardKernel.NormWeight=>GeneratedEncoderBackward.NormWeight,
        EncoderBackwardKernel.GatedGelu=>GeneratedEncoderBackward.GatedGelu,EncoderBackwardKernel.ContextProbability=>GeneratedEncoderBackward.ContextProbability,
        EncoderBackwardKernel.ContextValue=>GeneratedEncoderBackward.ContextValue,EncoderBackwardKernel.Softmax=>GeneratedEncoderBackward.Softmax,
        EncoderBackwardKernel.AttentionQuery=>GeneratedEncoderBackward.AttentionQuery,EncoderBackwardKernel.AttentionKey=>GeneratedEncoderBackward.AttentionKey,
        EncoderBackwardKernel.Rope=>GeneratedEncoderBackward.Rope,EncoderBackwardKernel.Join=>GeneratedEncoderBackward.Join,
        EncoderBackwardKernel.Embedding=>GeneratedEncoderBackward.Embedding,EncoderBackwardKernel.MarkerLoss=>GeneratedEncoderBackward.MarkerLoss,
        EncoderBackwardKernel.MarkerInput=>GeneratedEncoderBackward.MarkerInput,EncoderBackwardKernel.MarkerWeight=>GeneratedEncoderBackward.MarkerWeight,
        EncoderBackwardKernel.AdamW=>GeneratedEncoderBackward.AdamW,EncoderBackwardKernel.Finite=>GeneratedEncoderBackward.Finite,
        EncoderBackwardKernel.TiledLinear=>GeneratedEncoderBackward.TiledLinear,EncoderBackwardKernel.AdamWChecked=>GeneratedEncoderBackward.AdamWChecked,_=>throw new ArgumentOutOfRangeException(nameof(kernel))
    };
    internal unsafe void Run(EncoderBackwardKernel kernel,int work,ReadOnlySpan<K> arguments)
    {
        if(work<=0||kernel is EncoderBackwardKernel.TiledLinear or EncoderBackwardKernel.RegisterLinear or EncoderBackwardKernel.RegisterLinearHalf)
            throw new ArgumentOutOfRangeException(nameof(work));
        Launch(kernel,checked((uint)((work+255L)/256L)),1,256,1,arguments);
    }
    internal void Linear(CudaDeviceBuffer a,CudaDeviceBuffer b,CudaDeviceBuffer c,int rows,int shared,int columns,int mode)
    {
        if(rows<=0||shared<=0||columns<=0||mode is <0 or >2)throw new ArgumentOutOfRangeException(nameof(rows));
        Launch(EncoderBackwardKernel.TiledLinear,checked((uint)((columns+15L)/16)),checked((uint)((rows+15L)/16)),16,16,
            [K.View(a),K.View(b),K.View(c),K.Int(rows),K.Int(shared),K.Int(columns),K.Int(mode)]);
    }
    private unsafe void Launch(EncoderBackwardKernel kernel,uint gridX,uint gridY,uint blockX,uint blockY,ReadOnlySpan<K> arguments)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(arguments.Length is <1 or >16||(uint)kernel>=_functions.Length)throw new ArgumentOutOfRangeException(nameof(kernel));
        Span<byte> storage=stackalloc byte[arguments.Length*16];nint* pointers=stackalloc nint[arguments.Length];
        fixed(byte* begin=storage)
        {
            for(var i=0;i<arguments.Length;i++){var address=begin+i*16;pointers[i]=(nint)address;arguments[i].Write(address);}
            _device.Launch(_functions[(int)kernel],gridX,gridY,blockX,blockY,new ReadOnlySpan<nint>(pointers,arguments.Length));
        }
        if(_synchronizeEachLaunch)_device.Synchronize();
    }
    public void Dispose()
    {
        if(_disposed)return;_disposed=true;Exception? first=null;
        for(var i=_modules.Count-1;i>=0;i--)try{_modules[i].Dispose();}catch(Exception error){first??=error;}
        if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
    }
}
