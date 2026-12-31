use super::*;

// Both shaders read Y/UV plane SRVs and write one UAV. Each caller owns a heap sized
// for its in-flight dispatches, so presentation and capture can never rewrite each other's views.
pub(super) fn nv12_program(
    device: &ID3D12Device,
    source: &[u8],
    constants: u32,
    descriptors: u32,
) -> Result<
    (
        ID3D12RootSignature,
        ID3D12PipelineState,
        ID3D12DescriptorHeap,
    ),
    (i32, String),
> {
    unsafe {
        let mut cs_blob = None;
        let mut err_blob = None;
        D3DCompile(
            source.as_ptr() as *const c_void,
            source.strip_suffix(&[0]).unwrap_or(source).len(),
            None,
            None,
            None,
            s!("main"),
            s!("cs_5_0"),
            0,
            0,
            &mut cs_blob,
            Some(&mut err_blob),
        )
        .map_err(|e| (AR_ERR_GPU, format!("D3DCompile NV12 shader failed: {e}")))?;
        let cs = cs_blob.ok_or((AR_ERR_GPU, "D3DCompile returned null blob".into()))?;

        let ranges = [
            D3D12_DESCRIPTOR_RANGE {
                RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
                NumDescriptors: 2,
                BaseShaderRegister: 0,
                OffsetInDescriptorsFromTableStart: 0,
                ..Default::default()
            },
            D3D12_DESCRIPTOR_RANGE {
                RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_UAV,
                NumDescriptors: 1,
                BaseShaderRegister: 0,
                OffsetInDescriptorsFromTableStart: 2,
                ..Default::default()
            },
        ];
        let params = [
            D3D12_ROOT_PARAMETER {
                ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
                ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
                Anonymous: D3D12_ROOT_PARAMETER_0 {
                    DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                        NumDescriptorRanges: ranges.len() as u32,
                        pDescriptorRanges: ranges.as_ptr(),
                    },
                },
            },
            D3D12_ROOT_PARAMETER {
                ParameterType: D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
                ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
                Anonymous: D3D12_ROOT_PARAMETER_0 {
                    Constants: D3D12_ROOT_CONSTANTS {
                        ShaderRegister: 0,
                        RegisterSpace: 0,
                        Num32BitValues: constants,
                    },
                },
            },
        ];
        let rs_desc = D3D12_ROOT_SIGNATURE_DESC {
            NumParameters: params.len() as u32,
            pParameters: params.as_ptr(),
            Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
            ..Default::default()
        };
        let mut rs_blob = None;
        let mut rs_err = None;
        D3D12SerializeRootSignature(
            &rs_desc,
            D3D_ROOT_SIGNATURE_VERSION_1,
            &mut rs_blob,
            Some(&mut rs_err),
        )
        .map_err(|e| {
            (
                AR_ERR_GPU,
                format!("D3D12SerializeRootSignature failed: {e}"),
            )
        })?;
        let rs_blob = rs_blob.ok_or((AR_ERR_GPU, "root sig blob null".into()))?;
        let rs_slice = std::slice::from_raw_parts(
            rs_blob.GetBufferPointer() as *const u8,
            rs_blob.GetBufferSize(),
        );
        let root_sig: ID3D12RootSignature = device
            .CreateRootSignature(0, rs_slice)
            .map_err(|e| (AR_ERR_GPU, format!("CreateRootSignature failed: {e}")))?;

        let pso_desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
            pRootSignature: std::mem::ManuallyDrop::new(Some(root_sig.clone())),
            CS: D3D12_SHADER_BYTECODE {
                pShaderBytecode: cs.GetBufferPointer(),
                BytecodeLength: cs.GetBufferSize(),
            },
            ..Default::default()
        };
        let pso: windows::core::Result<ID3D12PipelineState> =
            device.CreateComputePipelineState(&pso_desc);
        let _ = std::mem::ManuallyDrop::into_inner(pso_desc.pRootSignature);

        let pso = pso.map_err(gpu_error)?;
        let heap_desc = D3D12_DESCRIPTOR_HEAP_DESC {
            Type: D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
            NumDescriptors: descriptors,
            Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
            NodeMask: 0,
        };
        let heap: ID3D12DescriptorHeap = device
            .CreateDescriptorHeap(&heap_desc)
            .map_err(|e| (AR_ERR_GPU, format!("CreateDescriptorHeap failed: {e}")))?;

        Ok((root_sig, pso, heap))
    }
}
