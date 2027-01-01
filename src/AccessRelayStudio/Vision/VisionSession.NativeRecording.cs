using System.Diagnostics;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;

namespace AccessRelayStudio.Vision;

internal sealed partial class VisionSession
{
    private EngineRecording? _nativeTraining, _nativeDiagnostic;
    private CancellationTokenSource? _recordingStart;
    private bool _nativeAcquisition;
    private bool _openingTraining;
    private TaskCompletionSource? _opened;
    private bool _nativeOpening => _opened != null;

    internal Task StartTrainingAsync(string directory, IVisionCaptureProfile profile, string sourceTitle,
        CancellationToken cancellation, VisionSettings? captureOverride = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_runtime.UsesNativeEngine)
            return StartNativeRecordingAsync(directory, profile, sourceTitle, null, captureOverride, cancellation);
        StartTraining(directory, profile, sourceTitle, captureOverride);
        return Task.CompletedTask;
    }

    private async Task StartNativeRecordingAsync(string folder, IVisionCaptureProfile? profile, string title,
        object? context, VisionSettings? calibration, CancellationToken cancellation)
    {
        RustEngineSession owner;
        NativeCapture capture;
        bool training = profile is not null;
        CancellationTokenSource start;
        TaskCompletionSource opened;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stopping || _change != null || _nativeCapture == null || _captureOwner == null || _stop == null ||
                !_status.Running || _status.CaptureWidth <= 0 || _status.SourceStale)
                throw new InvalidOperationException("Start live preview and wait for fresh gameplay before recording.");
            if (_nativeOpening || _nativeTraining is { Finished: false } || _nativeDiagnostic is { Finished: false })
                throw new InvalidOperationException("Finish saving the current recording first.");
            capture = _nativeCapture;
            owner = _captureOwner;
            if (training)
            {
                if (profile?.Id != capture.Profile?.Id) throw new InvalidOperationException("Restart preview with the selected profile.");
                if (calibration == null && !AnalysisEnabled && capture.Settings.TrainingCapture.EvidenceMode == VisionEvidenceMode.Automatic)
                    calibration = profile!.PrepareCalibrationCapture(capture.Settings, _status.CaptureWidth, _status.CaptureHeight);
                _runtime.SetVisionTrainingRecording(true);
                _trainingInhibited = true;
                _nativeTraining = null;
                _status = _status with { CanArm = false };
                owner.RevokeNow();
            }
            _openingTraining = training;
            _recordingStart = start = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token);
            _opened = opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        EngineRecording? result = null;
        try
        {
            nint window = capture.Source?.Hwnd ?? 0;
            uint pid = capture.Source?.ProcessId ?? 0;
            if (profile is not null)
            {
                result = await owner.RecordTrainingAsync(folder, profile, title, window, pid, start.Token, calibration).ConfigureAwait(false);
            }
            else
            {
                var selected = new
                {
                    selection = context, settings = capture.Settings,
                    captureTimeBasis = window == 0 ? CapturePipelineSnapshot.DecoderReceipt : CapturePipelineSnapshot.WindowReceipt,
                    appVersion = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(),
                    predictor = new { capture.Name, Action = _nativeAction }, engine = "rust", capture.Plan.RunId,
                    modelManifestHash = owner.AnalysisManifestHash
                };
                result = await owner.RecordAsync(UsesShotClips ? EngineRecordingMode.Clips : EngineRecordingMode.Images, folder,
                    new(capture.Source?.Title ?? "Xbox Remote Play", "BGRA8", capture.Plan.PrimaryId, selected),
                    window, pid, start.Token).ConfigureAwait(false);
            }
            lock (_gate)
            {
                if (training)
                {
                    var layout = (calibration ?? capture.Settings).TrainingCapture;
                    _nativeAcquisition = layout.EvidenceMode == VisionEvidenceMode.SceneFirst && layout.FeedbackRegion is null;
                    _nativeTraining = result;
                }
                else _nativeDiagnostic = result;
                if (!_stopping && _captureOwner == owner && !start.IsCancellationRequested) return;
            }
            await result.FinishAsync().ConfigureAwait(false);
            throw new OperationCanceledException("The capture ended while preparing the recording.", start.Token);
        }
        finally
        {
            lock (_gate)
            {
                _opened = null;
                _recordingStart = null;
                if (training && result == null)
                {
                    _trainingInhibited = false;
                    _runtime.SetVisionTrainingRecording(false);
                }
            }
            start.Dispose();
            opened.TrySetResult();
        }
    }

    private async Task FinishNativeRecordingAsync(bool training, CancellationToken cancellation)
    {
        Task? start;
        lock (_gate)
        {
            start = training == _openingTraining ? _opened?.Task : null;
            if (start is not null) _recordingStart?.Cancel();
        }
        if (start is not null) await start.WaitAsync(cancellation).ConfigureAwait(false);
        EngineRecording? result;
        lock (_gate) result = training ? _nativeTraining : _nativeDiagnostic;
        if (result != null) await result.FinishAsync(cancellation).ConfigureAwait(false);
        lock (_gate)
        {
            if (training && _nativeTraining == result && !(_nativeOpening && _openingTraining) && _trainingInhibited)
            {
                _trainingInhibited = false;
                _runtime.SetVisionTrainingRecording(false);
            }
        }
    }

    private async Task RequestNativeFinishAsync(bool training)
    {
        try { await FinishNativeRecordingAsync(training, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception error)
        {
            Trace.TraceWarning("Native recording finalization failed. {0}", error.Message);
            lock (_gate) _status = _status with { Message = error.Message };
        }
    }
}
