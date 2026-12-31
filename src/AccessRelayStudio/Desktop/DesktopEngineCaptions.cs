using System.Diagnostics;
using AccessRelayStudio.Audio;
using AccessRelayStudio.Core;
using AccessRelayStudio.RemotePlay;
using AccessRelayStudio.Vision;

namespace AccessRelayStudio.Desktop;

internal sealed partial class DesktopVisionService
{
    private sealed partial class Captions
    {
        private RustEngineCaptions? _nativeCaptions;
        private CancellationTokenSource? _preparing;
        private bool _engineOn;
        private long _lastSource;
        private VisionCrop? _engineRegion;
        private IVisualSpeakerProvider? _indicatorProvider;
        private ulong _providerRevision;

        private void SetEngineCaptions(bool enabled, int generation)
        {
            _error = "";
            _preparing?.Cancel();
            _preparing = null;
            _engineRegion = null;
            _indicatorProvider = null;
            _lastSource = 0;
            if (!enabled)
            {
                _engineOn = false;
                _nativeCaptions?.Stop();
                return;
            }

            var s = _settings;
            if (!CaptionModels.SpeechModels().Any(m => s.SpeechModel == "" || m.Id == s.SpeechModel))
                throw new InvalidOperationException("Choose an installed speech-to-text model in Live captions.");

            _nativeCaptions ??= new(_friends.GetValueOrDefault(ModelKey) ?? []);
            _engineOn = true;
            _timer.Start();
            _preparing = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
            _ = PrepareCaptionsAsync(_nativeCaptions, s, generation, _preparing);
        }

        private async Task PrepareCaptionsAsync(RustEngineCaptions native, CaptionSettings selected,
            int generation, CancellationTokenSource loading)
        {
            CaptionLaunch? launch = null;
            try
            {
                var stop = loading.Token;
                launch = await Task.Run(() => new CaptionLaunch(selected, stop), stop);
                if (stop.IsCancellationRequested || !_engineOn || _host._disposed || generation != _generation) return;
                // A slider or display setting can change while verification is
                // pending. Model/source changes already invalidate this generation.
                var current = _settings;
                var source = current.Visual == "off" ? null : CaptionTarget();
                native.Start(current, source, launch);
                launch = null; // Native adapter retains the verified file leases.
            }
            catch (Exception e)
            {
                if (loading.IsCancellationRequested || _host._disposed || generation != _generation) return;
                _engineOn = false;
                _error = e.Message;
            }
            finally
            {
                launch?.Dispose();
                if (_preparing == loading) _preparing = null;
                loading.Dispose();
            }
            if (!_host._disposed && generation == _generation) Refresh(true);
        }

        // Only source identity, geometry and optional immutable roster hints
        // cross the boundary. Pixel acquisition and OCR are entirely native.
        private CaptionSource CaptionTarget()
        {
            var s = _settings;
            var region = CaptionVisualWorker.RegionFor(s.Visual, s.Region);
            var provider = s.Visual == "game"
                ? _host._plugin as IVisualSpeakerProvider ?? _host._profile as IVisualSpeakerProvider : null;
            if (!ReferenceEquals(provider, _indicatorProvider))
            {
                _indicatorProvider = provider;
                ++_providerRevision;
            }
            string[] roster = [];
            if (provider != null)
            {
                try
                {
                    var suggested = provider.SpeakerRegion;
                    suggested.Validate();
                    roster = provider.SpeakerRoster.Take(64).Where(n => n is { Length: > 0 and <= 64 }).ToArray();
                    region = suggested;
                }
                catch (Exception) { /* Keep the configured crop when optional hints fail. */ }
            }
            _engineRegion = region;
            ulong engine = 0, generation = 0;
            try
            {
                if ((_host._nativeVision ?? _host._runtime()?.NativeEngine) is { } active)
                {
                    engine = active.NativeId;
                    generation = active.Generation;
                }
            }
            catch (ObjectDisposedException) { engine = generation = 0; }

            nint window = 0;
            uint pid = 0;
            var fallback = region;
            if (_host._direct)
            {
                if (_host._xboxPlayer is { } player)
                {
                    window = player.CaptionWindow;
                    pid = window == 0 ? 0 : (uint)Environment.ProcessId;
                    if (window != 0)
                    {
                        try
                        {
                            var adjusted = player.CaptionWindowCrop(region);
                            adjusted.Validate();
                            fallback = adjusted;
                        }
                        catch (Exception) { /* The player may be resizing. */ }
                    }
                }
            }
            else if (_host._sources.FirstOrDefault(x => SourceId(x) == _host._selectedSourceId) is { } selected)
            {
                window = selected.Hwnd;
                pid = selected.ProcessId;
            }
            _lastSource = Stopwatch.GetTimestamp();
            return new(engine, generation, window.ToInt64(), pid, _host._direct,
                _providerRevision, region, fallback, roster);
        }

        private bool RefreshEngineCaptions(long now, bool force)
        {
            if (_nativeCaptions is not { } native || (!force && !native.Running)) return false;
            try
            {
                if (native.Running && _settings.Visual != "off" &&
                    (force || Stopwatch.GetElapsedTime(_lastSource, now).TotalMilliseconds >= 250))
                    native.SetSource(CaptionTarget());
                bool changed = native.Poll(_engineOn ? CaptionChanged : null);
                if (native.Stopped)
                {
                    _error = native.Status;
                    _engineOn = false;
                    native.Stop();
                    return true;
                }
                return changed;
            }
            catch (Exception e)
            {
                ++_generation;
                _preparing?.Cancel();
                _engineOn = false;
                _error = e.Message;
                native.Dispose();
                _nativeCaptions = null;
                return true;
            }
        }
    }
}
