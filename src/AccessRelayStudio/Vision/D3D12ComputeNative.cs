using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AccessRelayStudio.Vision;

/// <summary>Fixed Windows SDK D3D12 ABI declarations with cached vtable delegates (no per-frame marshaling).</summary>
internal static partial class D3D12ComputeNative
{
    internal static readonly Guid IidDevice = new("189819f1-1db6-4b57-be54-1821339b85f7");
    internal static readonly Guid IidCommandQueue = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
    internal static readonly Guid IidCommandAllocator = new("6102dee4-af59-4b09-b999-b44d73f09b24");
    internal static readonly Guid IidGraphicsCommandList = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
    internal static readonly Guid IidDescriptorHeap = new("8efb471d-616c-4f49-90f7-127bb763fa51");
    internal static readonly Guid IidRootSignature = new("c54a6b66-72df-4ee8-8be5-a946a1429214");
    internal static readonly Guid IidPipelineState = new("765a30f3-f624-4c6f-a828-ace948622445");
    internal static readonly Guid IidResource = new("696442be-a72e-4059-bc79-5b5c98040fad");
    internal static readonly Guid IidFence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
    internal static readonly Guid IidDebug = new("344488b7-6846-474b-b989-f027448245e0");
    internal static readonly Guid IidDebug1 = new("affaa4ca-63fe-4d8e-b8ad-159000af4304");
    internal static readonly Guid IidInfoQueue = new("0742a90b-c387-483f-b946-30a7e4e61458");
    internal static readonly Guid IidDxgiFactory4 = new("1bc6ea02-ef36-464f-bf0c-21ca39e5168a");
    internal static readonly Guid IidDxgiAdapter1 = new("29038f61-3839-4626-91fd-086879011a05");

    internal const int FeatureLevel11_0 = 0xb000;
    internal const uint FormatR8Unorm = 61;
    internal const uint FormatR8G8Unorm = 49;
    internal const uint FormatNv12 = 103;
    internal const uint FormatUnknown = 0;
    internal const uint DefaultShader4ComponentMapping = 0x1688; // D3D12_ENCODE_SHADER_4_COMPONENT_MAPPING(0,1,2,3)

    // D3D12_RESOURCE_STATES
    internal const uint StateCommon = 0;
    internal const uint StateUnorderedAccess = 0x8;
    internal const uint StateNonPixelShaderResource = 0x40;
    internal const uint StateCopyDest = 0x400;
    internal const uint StateCopySource = 0x800;
    internal const uint StateGenericRead = 0x1 | 0x2 | 0x40 | 0x80 | 0x200 | 0x800;

    // D3D12_HEAP_TYPE
    internal const uint HeapDefault = 1;
    internal const uint HeapUpload = 2;
    internal const uint HeapReadback = 3;

    // D3D12_RESOURCE_DIMENSION
    internal const uint DimBuffer = 1;
    internal const uint DimTexture2D = 3;

    // D3D12_TEXTURE_LAYOUT
    internal const uint LayoutUnknown = 0;
    internal const uint LayoutRowMajor = 1;

    // D3D12_RESOURCE_FLAGS
    internal const uint FlagAllowUnorderedAccess = 0x4;

    // D3D12_COMMAND_LIST_TYPE
    internal const uint CmdDirect = 0;

    // D3D12_DESCRIPTOR_HEAP_TYPE
    internal const uint DescCbvSrvUav = 0;

    // D3D12_DESCRIPTOR_HEAP_FLAGS
    internal const uint DescHeapShaderVisible = 0x1;

    // D3D12_SRV_DIMENSION / UAV_DIMENSION
    internal const uint SrvDimBuffer = 1;
    internal const uint SrvDimTexture2D = 4;
    internal const uint UavDimBuffer = 1;

    // D3D12_ROOT_PARAMETER_TYPE
    internal const uint RootParamDescriptorTable = 0;
    internal const uint RootParam32BitConstants = 1;

    // D3D12_DESCRIPTOR_RANGE_TYPE
    internal const uint RangeSrv = 0;
    internal const uint RangeUav = 1;

    // D3D12_ROOT_SIGNATURE_VERSION
    internal const uint RootSigVersion1_0 = 1;

    // D3D12_MESSAGE_SEVERITY
    internal const int SeverityCorruption = 0;
    internal const int SeverityError = 1;
    internal const int SeverityWarning = 2;

    internal static void Release(ref nint ptr)
    {
        nint old = ptr;
        ptr = 0;
        if (old != 0) Marshal.Release(old);
    }

    internal static T Slot<T>(nint table, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(table, slot * nint.Size));

    private static readonly ConcurrentDictionary<nint, CmdListVtable> CmdListVtables = new();
    private static readonly ConcurrentDictionary<nint, QueueVtable> QueueVtables = new();
    private static readonly ConcurrentDictionary<nint, AllocatorVtable> AllocatorVtables = new();
    private static readonly ConcurrentDictionary<nint, FenceVtable> FenceVtables = new();
    private static readonly ConcurrentDictionary<nint, ResourceVtable> ResourceVtables = new();

    internal sealed class CmdListVtable(nint table)
    {
        internal readonly CloseCmdList Close = Slot<CloseCmdList>(table, 9);
        internal readonly ResetCmdList Reset = Slot<ResetCmdList>(table, 10);
        internal readonly DispatchFn Dispatch = Slot<DispatchFn>(table, 14);
        internal readonly CopyBufferRegionFn CopyBufferRegion = Slot<CopyBufferRegionFn>(table, 15);
        internal readonly CopyTextureRegionFn CopyTextureRegion = Slot<CopyTextureRegionFn>(table, 16);
        internal readonly CopyResourceFn CopyResource = Slot<CopyResourceFn>(table, 17);
        internal readonly SetPipelineStateFn SetPipelineState = Slot<SetPipelineStateFn>(table, 25);
        internal readonly ResourceBarrierFn ResourceBarrier = Slot<ResourceBarrierFn>(table, 26);
        internal readonly SetDescriptorHeapsFn SetDescriptorHeaps = Slot<SetDescriptorHeapsFn>(table, 28);
        internal readonly SetComputeRootSignatureFn SetComputeRootSignature = Slot<SetComputeRootSignatureFn>(table, 29);
        internal readonly SetComputeRootDescriptorTableFn SetComputeRootDescriptorTable = Slot<SetComputeRootDescriptorTableFn>(table, 31);
        internal readonly SetComputeRoot32BitConstantsFn SetComputeRoot32BitConstants = Slot<SetComputeRoot32BitConstantsFn>(table, 35);
    }

    internal sealed class QueueVtable(nint table)
    {
        internal readonly ExecuteCommandListsFn ExecuteCommandLists = Slot<ExecuteCommandListsFn>(table, 10);
        internal readonly SignalFn Signal = Slot<SignalFn>(table, 14);
        internal readonly WaitFn Wait = Slot<WaitFn>(table, 15);
    }

    internal sealed class AllocatorVtable(nint table)
    {
        internal readonly ResetAllocatorFn Reset = Slot<ResetAllocatorFn>(table, 8);
    }

    internal sealed class FenceVtable(nint table)
    {
        internal readonly GetCompletedValueFn GetCompletedValue = Slot<GetCompletedValueFn>(table, 8);
        internal readonly SetEventOnCompletionFn SetEventOnCompletion = Slot<SetEventOnCompletionFn>(table, 9);
    }

    internal sealed class ResourceVtable(nint table)
    {
        internal readonly GetDeviceFn GetDevice = Slot<GetDeviceFn>(table, 7);
        internal readonly MapFn Map = Slot<MapFn>(table, 8);
        internal readonly UnmapFn Unmap = Slot<UnmapFn>(table, 9);
        internal readonly GetResourceDescFn GetDesc = Slot<GetResourceDescFn>(table, 10);
    }

    internal static CmdListVtable ForCmdList(nint obj) => CmdListVtables.GetOrAdd(Marshal.ReadIntPtr(obj), static t => new(t));
    internal static QueueVtable ForQueue(nint obj) => QueueVtables.GetOrAdd(Marshal.ReadIntPtr(obj), static t => new(t));
    internal static AllocatorVtable ForAllocator(nint obj) => AllocatorVtables.GetOrAdd(Marshal.ReadIntPtr(obj), static t => new(t));
    internal static FenceVtable ForFence(nint obj) => FenceVtables.GetOrAdd(Marshal.ReadIntPtr(obj), static t => new(t));
    internal static ResourceVtable ForResource(nint obj) => ResourceVtables.GetOrAdd(Marshal.ReadIntPtr(obj), static t => new(t));

    // Structs matching Windows SDK x64 layout
    [StructLayout(LayoutKind.Sequential)]
    internal struct SampleDesc { public uint Count, Quality; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ResourceDesc
    {
        public uint Dimension;
        public ulong Alignment;
        public ulong Width;
        public uint Height;
        public ushort DepthOrArraySize;
        public ushort MipLevels;
        public uint Format;
        public SampleDesc SampleDesc;
        public uint Layout;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct HeapProperties
    {
        public uint Type;
        public uint CpuPageProperty;
        public uint MemoryPoolPreference;
        public uint CreationNodeMask;
        public uint VisibleNodeMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Range { public nuint Begin, End; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CommandQueueDesc { public uint Type; public int Priority; public uint Flags; public uint NodeMask; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DescriptorHeapDesc { public uint Type, NumDescriptors, Flags, NodeMask; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ShaderBytecode { public nint Bytecode; public nuint BytecodeLength; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CachedPipelineState { public nint CachedBlob; public nuint CachedBlobSizeInBytes; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ComputePipelineStateDesc
    {
        public nint RootSignature;
        public ShaderBytecode CS;
        public uint NodeMask;
        public CachedPipelineState CachedPSO;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DescriptorRange
    {
        public uint RangeType, NumDescriptors, BaseShaderRegister, RegisterSpace, OffsetInDescriptorsFromTableStart;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RootDescriptorTable { public uint NumDescriptorRanges; public nint DescriptorRanges; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RootConstants { public uint ShaderRegister, RegisterSpace, Num32BitValues; }

    [StructLayout(LayoutKind.Explicit)]
    internal struct RootParameter
    {
        [FieldOffset(0)] public uint ParameterType;
        [FieldOffset(8)] public RootDescriptorTable DescriptorTable;
        [FieldOffset(8)] public RootConstants Constants;
        [FieldOffset(24)] public uint ShaderVisibility;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RootSignatureDesc
    {
        public uint NumParameters;
        public nint Parameters;
        public uint NumStaticSamplers;
        public nint StaticSamplers;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Tex2DSrv
    {
        public uint MostDetailedMip, MipLevels, PlaneSlice;
        public float ResourceMinLodClamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BufferSrv
    {
        public ulong FirstElement;
        public uint NumElements, StructureByteStride, Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct SrvDesc
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public uint ViewDimension;
        [FieldOffset(8)] public uint Shader4ComponentMapping;
        [FieldOffset(16)] public Tex2DSrv Texture2D;
        [FieldOffset(16)] public BufferSrv Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BufferUav
    {
        public ulong FirstElement;
        public uint NumElements, StructureByteStride;
        public ulong CounterOffsetInBytes;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct UavDesc
    {
        [FieldOffset(0)] public uint Format;
        [FieldOffset(4)] public uint ViewDimension;
        [FieldOffset(8)] public BufferUav Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ResourceTransitionBarrier
    {
        public nint Resource;
        public uint Subresource;
        public uint StateBefore;
        public uint StateAfter;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    internal struct ResourceBarrierDesc
    {
        [FieldOffset(0)] public uint Type; // 0 = TRANSITION
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public ResourceTransitionBarrier Transition;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SubresourceFootprint { public uint Format, Width, Height, Depth, RowPitch; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PlacedSubresourceFootprint { public ulong Offset; public SubresourceFootprint Footprint; }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    internal struct TextureCopyLocation
    {
        [FieldOffset(0)] public nint Resource;
        [FieldOffset(8)] public uint Type; // 0 = SUBRESOURCE_INDEX, 1 = PLACED_FOOTPRINT
        [FieldOffset(16)] public PlacedSubresourceFootprint PlacedFootprint;
        [FieldOffset(16)] public uint SubresourceIndex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct InfoQueueMessage
    {
        public int Category;
        public int Severity;
        public int Id;
        public nint Description;
        public nuint DescriptionByteLength;
    }

    // COM delegates
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int GetDeviceFn(nint self, in Guid riid, out nint device);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateCommandQueueFn(nint self, in CommandQueueDesc desc, in Guid riid, out nint queue);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateCommandAllocatorFn(nint self, uint type, in Guid riid, out nint allocator);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateCommandListFn(nint self, uint nodeMask, uint type, nint allocator, nint initialState, in Guid riid, out nint cmdList);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateDescriptorHeapFn(nint self, in DescriptorHeapDesc desc, in Guid riid, out nint heap);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate uint GetDescriptorIncrementFn(nint self, uint type);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateRootSignatureFn(nint self, uint nodeMask, nint blob, nuint blobLen, in Guid riid, out nint rootSig);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void CreateSrvFn(nint self, nint resource, in SrvDesc desc, ulong destCpuHandle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void CreateUavFn(nint self, nint resource, nint counterResource, in UavDesc desc, ulong destCpuHandle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateCommittedResourceFn(nint self, in HeapProperties heapProps, uint heapFlags, in ResourceDesc desc, uint initialState, nint clearValue, in Guid riid, out nint resource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateComputePsoFn(nint self, in ComputePipelineStateDesc desc, in Guid riid, out nint pso);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CreateFenceFn(nint self, ulong initialValue, uint flags, in Guid riid, out nint fence);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void ExecuteCommandListsFn(nint self, uint count, [In] nint[] lists);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int SignalFn(nint self, nint fence, ulong value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int WaitFn(nint self, nint fence, ulong value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int ResetAllocatorFn(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int CloseCmdList(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int ResetCmdList(nint self, nint allocator, nint initialState);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void DispatchFn(nint self, uint x, uint y, uint z);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void CopyBufferRegionFn(nint self, nint dst, ulong dstOffset, nint src, ulong srcOffset, ulong bytes);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void CopyTextureRegionFn(nint self, in TextureCopyLocation dst, uint dstX, uint dstY, uint dstZ, in TextureCopyLocation src, nint srcBox);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void CopyResourceFn(nint self, nint dst, nint src);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void SetPipelineStateFn(nint self, nint pso);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void ResourceBarrierFn(nint self, uint numBarriers, in ResourceBarrierDesc barriers);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void SetDescriptorHeapsFn(nint self, uint numHeaps, [In] nint[] heaps);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void SetComputeRootSignatureFn(nint self, nint rootSig);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void SetComputeRootDescriptorTableFn(nint self, uint rootParamIndex, ulong baseGpuHandle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void SetComputeRoot32BitConstantsFn(nint self, uint rootParamIndex, uint num32BitValues, nint srcData, uint destOffset);

    // MSVC x64 returns non-scalar structs (even 8-byte D3D12_*_DESCRIPTOR_HANDLE) via hidden out-pointer in RDX.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void GetDescriptorHandleStartFn(nint self, out ulong handle);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int MapFn(nint self, uint subresource, nint readRange, out nint data);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void UnmapFn(nint self, uint subresource, nint writtenRange);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate void GetResourceDescFn(nint self, out ResourceDesc desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate ulong GetCompletedValueFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] internal delegate int SetEventOnCompletionFn(nint self, ulong value, nint hEvent);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void EnableDebugLayerFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetGpuBasedValidationFn(nint self, [MarshalAs(UnmanagedType.Bool)] bool enable);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate ulong GetNumMessagesFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetMessageFn(nint self, ulong index, nint msg, ref nuint byteLen);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void ClearMessagesFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumWarpAdapterFn(nint self, in Guid riid, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumAdapters1Fn(nint self, uint index, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nint BlobPtrFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate nuint BlobLenFn(nint self);

    [LibraryImport("d3d12.dll")]
    internal static partial int D3D12CreateDevice(nint adapter, int minFeatureLevel, in Guid riid, out nint device);
    [LibraryImport("d3d12.dll")]
    internal static partial int D3D12GetDebugInterface(in Guid riid, out nint debug);
    [LibraryImport("d3d12.dll")]
    internal static partial int D3D12SerializeRootSignature(in RootSignatureDesc desc, uint version, out nint blob, out nint errorBlob);
    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(in Guid riid, out nint factory);

    internal static bool TryEnableDebugLayer(bool gpuBasedValidation)
    {
        nint debug = 0, debug1 = 0;
        try
        {
            if (D3D12GetDebugInterface(in IidDebug, out debug) < 0 || debug == 0) return false;
            Slot<EnableDebugLayerFn>(Marshal.ReadIntPtr(debug), 3)(debug);
            if (gpuBasedValidation && Marshal.QueryInterface(debug, in IidDebug1, out debug1) >= 0 && debug1 != 0)
                Slot<SetGpuBasedValidationFn>(Marshal.ReadIntPtr(debug1), 4)(debug1, true);
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or COMException)
        {
            return false;
        }
        finally
        {
            Release(ref debug1);
            Release(ref debug);
        }
    }

    internal static nint CreateDevice(bool warp)
    {
        nint factory = 0, adapter = 0;
        try
        {
            if (CreateDXGIFactory1(in IidDxgiFactory4, out factory) < 0 || factory == 0)
                throw new NotSupportedException("IDXGIFactory4 unavailable.");
            var table = Marshal.ReadIntPtr(factory);
            int hr = warp
                ? Slot<EnumWarpAdapterFn>(table, 27)(factory, in IidDxgiAdapter1, out adapter)
                : Slot<EnumAdapters1Fn>(table, 12)(factory, 0, out adapter);
            Marshal.ThrowExceptionForHR(hr);
            Marshal.ThrowExceptionForHR(D3D12CreateDevice(adapter, FeatureLevel11_0, in IidDevice, out var device));
            return device;
        }
        finally
        {
            Release(ref adapter);
            Release(ref factory);
        }
    }

    internal static void DrainInfoQueue(nint device, out int errors, out int warnings, List<string>? messages = null)
    {
        errors = warnings = 0;
        nint queue = 0;
        if (device == 0 || Marshal.QueryInterface(device, in IidInfoQueue, out queue) < 0 || queue == 0) return;
        try
        {
            var table = Marshal.ReadIntPtr(queue);
            // ID3D12InfoQueue inherits IUnknown (0-2); check actual vtable layout:
            // GetNumStoredMessages = 13, GetMessage = 12, ClearStoredMessages = 17
            // Wait: verify exact order from d3d12sdklayers.h:
            // 3 SetMessageCountLimit, 4 ClearStoredMessages, 5 GetMessage, 6 GetNumMessagesAllowedByStorageFilter,
            // 7 GetNumMessagesDeniedByStorageFilter, 8 GetNumStoredMessages, 9 GetNumStoredMessagesAllowedByRetrievalFilter...
            ulong count = Slot<GetNumMessagesFn>(table, 8)(queue);
            var getMsg = Slot<GetMessageFn>(table, 5);
            for (ulong i = 0; i < count; i++)
            {
                nuint len = 0;
                getMsg(queue, i, 0, ref len);
                if (len == 0 || len > 1024 * 1024) continue;
                nint buf = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (getMsg(queue, i, buf, ref len) < 0) continue;
                    var msg = Marshal.PtrToStructure<InfoQueueMessage>(buf);
                    if (msg.Severity is SeverityCorruption or SeverityError) errors++;
                    else if (msg.Severity == SeverityWarning) warnings++;
                    if (messages is not null && msg.Description != 0)
                        messages.Add($"[sev={msg.Severity} id={msg.Id}] {Marshal.PtrToStringAnsi(msg.Description) ?? ""}");
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            Slot<ClearMessagesFn>(table, 4)(queue);
        }
        finally { Release(ref queue); }
    }

    internal static nint CreateRootSignature(nint device, in RootSignatureDesc desc)
    {
        nint blob = 0, err = 0;
        try
        {
            int hr = D3D12SerializeRootSignature(in desc, RootSigVersion1_0, out blob, out err);
            if (hr < 0)
            {
                string detail = "";
                if (err != 0)
                {
                    var vt = Marshal.ReadIntPtr(err);
                    detail = Marshal.PtrToStringAnsi(Slot<BlobPtrFn>(vt, 3)(err), (int)Math.Min(Slot<BlobLenFn>(vt, 4)(err), 4096)) ?? "";
                }
                throw new InvalidOperationException("D3D12 root signature failed: " + detail, Marshal.GetExceptionForHR(hr));
            }
            var blobVt = Marshal.ReadIntPtr(blob);
            nint ptr = Slot<BlobPtrFn>(blobVt, 3)(blob);
            nuint len = Slot<BlobLenFn>(blobVt, 4)(blob);
            Marshal.ThrowExceptionForHR(Slot<CreateRootSignatureFn>(Marshal.ReadIntPtr(device), 16)(device, 0, ptr, len, in IidRootSignature, out var rootSig));
            return rootSig;
        }
        finally
        {
            Release(ref err);
            Release(ref blob);
        }
    }

    internal static nint CreateBufferResource(nint device, ulong bytes, uint heapType, uint initialState, uint flags = 0)
    {
        var hp = new HeapProperties { Type = heapType, CreationNodeMask = 1, VisibleNodeMask = 1 };
        var desc = new ResourceDesc
        {
            Dimension = DimBuffer,
            Width = bytes,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = FormatUnknown,
            SampleDesc = new() { Count = 1 },
            Layout = LayoutRowMajor,
            Flags = flags
        };
        Marshal.ThrowExceptionForHR(Slot<CreateCommittedResourceFn>(Marshal.ReadIntPtr(device), 27)(
            device, in hp, 0, in desc, initialState, 0, in IidResource, out var resource));
        return resource;
    }

    internal static nint CreateTexture2DResource(nint device, uint width, uint height, uint format, uint initialState, uint flags = 0)
    {
        var hp = new HeapProperties { Type = HeapDefault, CreationNodeMask = 1, VisibleNodeMask = 1 };
        var desc = new ResourceDesc
        {
            Dimension = DimTexture2D,
            Width = width,
            Height = height,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = format,
            SampleDesc = new() { Count = 1 },
            Layout = LayoutUnknown,
            Flags = flags
        };
        Marshal.ThrowExceptionForHR(Slot<CreateCommittedResourceFn>(Marshal.ReadIntPtr(device), 27)(
            device, in hp, 0, in desc, initialState, 0, in IidResource, out var resource));
        return resource;
    }

    internal static nint CreateComputePso(nint device, nint rootSig, byte[] bytecode)
    {
        var pin = GCHandle.Alloc(bytecode, GCHandleType.Pinned);
        try
        {
            var desc = new ComputePipelineStateDesc
            {
                RootSignature = rootSig,
                CS = new() { Bytecode = pin.AddrOfPinnedObject(), BytecodeLength = (nuint)bytecode.Length }
            };
            int hr = Slot<CreateComputePsoFn>(Marshal.ReadIntPtr(device), 11)(
                device, in desc, in IidPipelineState, out var pso);
            if (hr < 0)
            {
                var msgs = new List<string>();
                DrainInfoQueue(device, out _, out _, msgs);
                throw new InvalidOperationException($"CreateComputePso failed (0x{hr:X8}): {string.Join(" | ", msgs)}", Marshal.GetExceptionForHR(hr));
            }
            return pso;
        }
        finally { pin.Free(); }
    }

    internal static ResourceBarrierDesc Transition(nint resource, uint before, uint after, uint subresource = uint.MaxValue) => new()
    {
        Type = 0,
        Flags = 0,
        Transition = new() { Resource = resource, Subresource = subresource, StateBefore = before, StateAfter = after }
    };
}
