//! Native Xbox Remote Play media engine (`AccessRelay.MediaEngine.dll`).
//! Integrates the sans-I/O `access-relay-transport` crate behind a versioned,
//! panic-safe C ABI alongside tiered D3D12/D3D11/software decode, DXGI swap-chain
//! presentation, and audio/voice scaffolds.

pub mod abi;
pub mod audio;
pub(crate) mod captions;
mod channel;
pub mod clock;
pub mod control;
mod engine;
mod journal;
pub mod live_v3;
pub mod motion_v1;
mod platform;
mod recording;
pub mod vision;
mod video;
pub mod d3d12;
pub mod d3d12_video;
pub mod decode;
pub mod session;
pub(crate) mod speech;
pub mod stream;
pub mod sps;

pub use abi::*;

#[cfg(test)]
mod tests;
