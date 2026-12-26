using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Valve.VR;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;

using OVR = Valve.VR.OpenVR;

namespace LiveCaptionsTranslator.utils
{
    /*
     * Shows the subtitles inside VR as a SteamVR overlay that follows the headset or a controller,
     * plus a panel in the SteamVR dashboard to control it without taking the headset off.
     * Runs on its own thread; connects when SteamVR is running and the overlay is enabled,
     * and lets go when SteamVR quits. It never starts SteamVR by itself.
     */
    public static class VrSubtitleOverlay
    {
        private const string OVERLAY_KEY = "livecaptions.translator.subtitles";
        private const string OVERLAY_NAME = "LiveCaptions Translator";
        private const string DASHBOARD_KEY = "livecaptions.translator.dashboard";
        private const string DASHBOARD_NAME = "Subtitles";
        // Fixed texture sizes, kept under 1 MB, the limit for raw overlay uploads.
        // Subtitle text is anchored to the bottom so the panel doesn't jump around.
        private const int TEXTURE_WIDTH = 768;
        private const int TEXTURE_HEIGHT = 320;
        private const int PANEL_WIDTH = 640;
        private const int PANEL_HEIGHT = 400;

        private static Thread? thread = null;
        private static volatile bool isStopping = false;
        private static volatile bool isDirty = true;
        private static volatile bool isPanelDirty = true;
        private static ulong overlayHandle = 0;
        private static ulong dashboardHandle = 0;
        private static ulong thumbnailHandle = 0;
        private static bool isConnected = false;

        // Diagnostics: what the overlay thread is doing, written to `vr_overlay.log`.
        private const string LOG_FILE = "vr_overlay.log";
        private static volatile string currentStep = "starting";
        private static DateTime lastLoopTime = DateTime.UtcNow;
        private static long textureUpdates = 0;
        private static Timer? watchdog = null;

        // SteamVR refuses raw texture uploads after about 200 on one connection (RequestFailed),
        // so upload only when the shown text changes, at most a few times per second,
        // and reconnect before reaching that limit.
        private static readonly TimeSpan MIN_UPLOAD_INTERVAL = TimeSpan.FromMilliseconds(400);
        private const int UPLOADS_PER_CONNECTION = 150;
        private static int uploadsSinceConnect = 0;
        private static DateTime lastUploadTime = DateTime.MinValue;
        private static string lastContent = "";
        private static string lastSubtitleText = "";
        private static string? cachedThumbnailPath = null;

        // Fading out after silence.
        private static readonly TimeSpan FADE_DURATION = TimeSpan.FromSeconds(1);
        private static DateTime lastNewTextTime = DateTime.UtcNow;
        private static float currentAlpha = 1;

        // Smooth head follow: the panel eases towards its spot in front of the eyes and stays upright.
        private const double FOLLOW_TIME_CONSTANT = 0.35;
        private static bool hasFollowPose = false;
        private static double followX, followY, followZ;
        private static DateTime lastFollowTime = DateTime.UtcNow;

        // Dashboard panel: status refreshes at most this often; button presses redraw right away.
        private static readonly TimeSpan PANEL_REFRESH_INTERVAL = TimeSpan.FromSeconds(2);
        private static DateTime lastPanelRender = DateTime.MinValue;
        private static List<PanelButton> panelButtons = [];

        // `OnClick` null: a plain label between buttons.
        private record PanelButton(Rect Bounds, string Label, bool IsActive, Action? OnClick);

        public static event Action? StatusChanged;
        public static string Status { get; private set; } = "Off";

        private static VrOverlaySetting Settings => Translator.Setting.VrOverlay;

        public static void Start()
        {
            if (thread != null)
                return;
            Translator.Caption.PropertyChanged += OnCaptionChanged;
            Settings.PropertyChanged += (sender, args) =>
            {
                isDirty = true;
                isPanelDirty = true;
                if (args.PropertyName == "Anchor")
                    hasFollowPose = false;
            };
            SpeechTranscriber.StatusChanged += () => isPanelDirty = true;
            ApiCreditGuard.Changed += () => isPanelDirty = true;
            UsageTracker.Changed += () => isPanelDirty = true;

            thread = new Thread(Run) { IsBackground = true, Name = "VR subtitle overlay" };
            thread.Start();
            // Logs where the overlay thread is if it stops looping.
            watchdog = new Timer(_ =>
            {
                var idle = DateTime.UtcNow - lastLoopTime;
                if (isConnected && idle > TimeSpan.FromSeconds(10))
                    Log($"Overlay thread has not looped for {idle.TotalSeconds:0}s, stuck at: {currentStep}");
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }

        public static void Stop()
        {
            isStopping = true;
            watchdog?.Dispose();
            watchdog = null;
            thread?.Join(TimeSpan.FromSeconds(2));
        }

        private static void OnCaptionChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is "DisplayTranslatedCaption" or "DisplayPreviousTranslations" or
                "DisplayLogCards" or "DisplayOriginalCaption" or null)
                isDirty = true;
        }

        private static void SetStatus(string status)
        {
            if (Status == status)
                return;
            Status = status;
            StatusChanged?.Invoke();
        }

        private static void Run()
        {
            var lastTransformUpdate = DateTime.MinValue;
            while (!isStopping)
            {
                lastLoopTime = DateTime.UtcNow;
                try
                {
                    if (!Settings.Enabled)
                    {
                        Disconnect();
                        SetStatus("Off");
                        Thread.Sleep(500);
                        continue;
                    }

                    if (!isConnected)
                    {
                        // Only connect to a running SteamVR; connecting would otherwise launch it.
                        var vrServers = Process.GetProcessesByName("vrserver");
                        bool isSteamVRRunning = vrServers.Length > 0;
                        foreach (var vrServer in vrServers)
                            vrServer.Dispose();
                        if (!isSteamVRRunning)
                        {
                            SetStatus("Waiting for SteamVR...");
                            Thread.Sleep(3000);
                            continue;
                        }
                        currentStep = "connecting";
                        if (!TryConnect())
                        {
                            SetStatus("Waiting for SteamVR...");
                            Thread.Sleep(3000);
                            continue;
                        }
                        isDirty = true;
                        isPanelDirty = true;
                        lastTransformUpdate = DateTime.MinValue;
                    }

                    currentStep = "polling events";
                    if (!PumpEvents())
                        continue;

                    bool isSmooth = Settings.Anchor == VrOverlaySetting.ANCHOR_HEAD_SMOOTH;
                    currentStep = "updating position";
                    if (isSmooth)
                        UpdateSmoothFollow();
                    // Controllers can switch on or change index at any time.
                    else if (isDirty || DateTime.UtcNow - lastTransformUpdate > TimeSpan.FromSeconds(1))
                    {
                        UpdateTransform();
                        lastTransformUpdate = DateTime.UtcNow;
                    }

                    if (isDirty)
                    {
                        isDirty = false;
                        UpdateTexture();
                    }
                    currentStep = "fading";
                    UpdateFade();

                    currentStep = "updating the dashboard panel";
                    UpdatePanel();

                    currentStep = "idle";
                    Thread.Sleep(isSmooth ? 20 : 50);
                }
                catch (Exception ex)
                {
                    Log($"Error at {currentStep}, reconnecting: {ex}");
                    SetStatus($"[ERROR] {ex.Message}");
                    Disconnect();
                    Thread.Sleep(3000);
                }
            }
            Disconnect();
        }

        // SteamVR transiently refuses connections while starting up or shutting down (e.g. Init_ShuttingDown, IPC/215).
        private static bool IsTransientInitError(EVRInitError error)
        {
            int code = (int)error;
            return error is EVRInitError.Init_ShuttingDown or EVRInitError.Init_Retry
                or EVRInitError.Init_NoServerForBackgroundApp or EVRInitError.Init_HmdNotFound
                or EVRInitError.Init_HmdNotFoundPresenceFailed
                or EVRInitError.IPC_ConnectFailed or EVRInitError.IPC_ConnectFailedAfterTargetExited
                or EVRInitError.IPC_NamespaceUnavailable or EVRInitError.IPC_SharedStateInitFailed
                || code is >= 200 and < 300;
        }

        private static bool TryConnect()
        {
            var error = EVRInitError.None;
            OVR.Init(ref error, EVRApplicationType.VRApplication_Overlay, "");
            if (error != EVRInitError.None)
            {
                if (IsTransientInitError(error))
                    return false;
                throw new InvalidOperationException($"Cannot connect to SteamVR ({error}).");
            }
            FinishConnect();
            return true;
        }

        private static void Connect()
        {
            var error = EVRInitError.None;
            OVR.Init(ref error, EVRApplicationType.VRApplication_Overlay, "");
            if (error != EVRInitError.None)
                throw new InvalidOperationException($"Cannot connect to SteamVR ({error}).");
            FinishConnect();
        }

        private static void FinishConnect()
        {
            isConnected = true;

            var overlayError = OVR.Overlay.CreateOverlay(OVERLAY_KEY, OVERLAY_NAME, ref overlayHandle);
            if (overlayError != EVROverlayError.None)
                throw new InvalidOperationException($"Cannot create the VR overlay ({overlayError}).");
            CreateDashboardPanel();

            lastContent = "";
            uploadsSinceConnect = 0;
            currentAlpha = 1;
            hasFollowPose = false;
            SetStatus("Showing subtitles in VR");
        }

        private static void Disconnect()
        {
            if (!isConnected)
                return;
            try
            {
                if (overlayHandle != 0)
                    OVR.Overlay?.DestroyOverlay(overlayHandle);
                if (dashboardHandle != 0)
                    OVR.Overlay?.DestroyOverlay(dashboardHandle);
                OVR.Shutdown();
            }
            catch (Exception) { }
            overlayHandle = 0;
            dashboardHandle = 0;
            thumbnailHandle = 0;
            isConnected = false;
        }

        private static void Reconnect()
        {
            Disconnect();
            Connect();
            // A dashboard upload can reconnect too; restore the subtitle texture on the new handle.
            isDirty = true;
            if (Settings.Anchor != VrOverlaySetting.ANCHOR_HEAD_SMOOTH)
                UpdateTransform();
            isPanelDirty = true;
        }

        // Returns false when SteamVR is quitting.
        private static bool PumpEvents()
        {
            var vrEvent = new VREvent_t();
            uint size = (uint)Marshal.SizeOf<VREvent_t>();
            while (OVR.System.PollNextEvent(ref vrEvent, size))
            {
                if (vrEvent.eventType == (uint)EVREventType.VREvent_Quit)
                {
                    OVR.System.AcknowledgeQuit_Exiting();
                    Disconnect();
                    SetStatus("Waiting for SteamVR...");
                    return false;
                }
            }

            // Clicks on the dashboard panel (laser pointer).
            while (dashboardHandle != 0 && OVR.Overlay.PollNextOverlayEvent(dashboardHandle, ref vrEvent, size))
            {
                if (vrEvent.eventType == (uint)EVREventType.VREvent_MouseButtonDown)
                {
                    // Mouse coordinates start at the bottom left.
                    var point = new Point(vrEvent.data.mouse.x, PANEL_HEIGHT - vrEvent.data.mouse.y);
                    var button = panelButtons.FirstOrDefault(b => b.OnClick != null && b.Bounds.Contains(point));
                    if (button != null)
                    {
                        button.OnClick!();
                        isPanelDirty = true;
                        lastPanelRender = DateTime.MinValue;
                    }
                }
                else if (vrEvent.eventType == (uint)EVREventType.VREvent_OverlayShown)
                    isPanelDirty = true;
            }
            return true;
        }

        #region Position

        private static void UpdateTransform()
        {
            var settings = Settings;
            OVR.Overlay.SetOverlayWidthInMeters(overlayHandle, (float)Math.Clamp(settings.Width, 0.1, 3.0));

            uint device = OVR.k_unTrackedDeviceIndex_Hmd;
            HmdMatrix34_t transform;
            var role = settings.Anchor switch
            {
                VrOverlaySetting.ANCHOR_LEFT_HAND => ETrackedControllerRole.LeftHand,
                VrOverlaySetting.ANCHOR_RIGHT_HAND => ETrackedControllerRole.RightHand,
                _ => ETrackedControllerRole.Invalid
            };
            uint controller = role == ETrackedControllerRole.Invalid
                ? OVR.k_unTrackedDeviceIndexInvalid
                : OVR.System.GetTrackedDeviceIndexForControllerRole(role);

            if (controller != OVR.k_unTrackedDeviceIndexInvalid)
            {
                // Like a wrist display: just above the controller, tilted towards the face.
                device = controller;
                transform = PitchMatrix(-50, 0, 0.05, 0.10);
            }
            else
            {
                // In front of the eyes, slightly below eye level by default.
                transform = PitchMatrix(0, 0, settings.Height, -Math.Clamp(settings.Distance, 0.3, 5.0));
            }
            OVR.Overlay.SetOverlayTransformTrackedDeviceRelative(overlayHandle, device, ref transform);
        }

        private static void UpdateSmoothFollow()
        {
            var settings = Settings;
            OVR.Overlay.SetOverlayWidthInMeters(overlayHandle, (float)Math.Clamp(settings.Width, 0.1, 3.0));

            var poses = new TrackedDevicePose_t[1];
            OVR.System.GetDeviceToAbsoluteTrackingPose(ETrackingUniverseOrigin.TrackingUniverseStanding, 0, poses);
            if (!poses[0].bPoseIsValid)
                return;
            var head = poses[0].mDeviceToAbsoluteTracking;

            // Where the head looks, ignoring up/down so the panel doesn't fly over the head.
            double forwardX = -head.m2, forwardZ = -head.m10;
            double length = Math.Sqrt(forwardX * forwardX + forwardZ * forwardZ);
            if (length < 0.2)
                return;
            double distance = Math.Clamp(settings.Distance, 0.3, 5.0);
            double targetX = head.m3 + forwardX / length * distance;
            double targetY = head.m7 + settings.Height;
            double targetZ = head.m11 + forwardZ / length * distance;

            var now = DateTime.UtcNow;
            double step = 1 - Math.Exp(-(now - lastFollowTime).TotalSeconds / FOLLOW_TIME_CONSTANT);
            lastFollowTime = now;
            if (!hasFollowPose)
            {
                (followX, followY, followZ) = (targetX, targetY, targetZ);
                hasFollowPose = true;
            }
            else
            {
                followX += (targetX - followX) * step;
                followY += (targetY - followY) * step;
                followZ += (targetZ - followZ) * step;
            }

            // Upright, turned to face the head.
            double yaw = Math.Atan2(head.m3 - followX, head.m11 - followZ);
            float cos = (float)Math.Cos(yaw), sin = (float)Math.Sin(yaw);
            var transform = new HmdMatrix34_t
            {
                m0 = cos,
                m1 = 0,
                m2 = sin,
                m3 = (float)followX,
                m4 = 0,
                m5 = 1,
                m6 = 0,
                m7 = (float)followY,
                m8 = -sin,
                m9 = 0,
                m10 = cos,
                m11 = (float)followZ
            };
            OVR.Overlay.SetOverlayTransformAbsolute(overlayHandle, ETrackingUniverseOrigin.TrackingUniverseStanding, ref transform);
        }

        // Rotation around the X axis (degrees) plus a translation (meters).
        private static HmdMatrix34_t PitchMatrix(double pitchDegrees, double x, double y, double z)
        {
            double angle = pitchDegrees * Math.PI / 180;
            float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
            return new HmdMatrix34_t
            {
                m0 = 1,
                m1 = 0,
                m2 = 0,
                m3 = (float)x,
                m4 = 0,
                m5 = cos,
                m6 = -sin,
                m7 = (float)y,
                m8 = 0,
                m9 = sin,
                m10 = cos,
                m11 = (float)z
            };
        }

        #endregion

        #region Subtitles

        private static void UpdateTexture()
        {
            var settings = Settings;
            if (!settings.SubtitlesVisible)
            {
                OVR.Overlay.HideOverlay(overlayHandle);
                lastContent = "";
                return;
            }

            var caption = Translator.Caption;
            string current = RegexPatterns.NoticePrefix().Replace(caption.DisplayTranslatedCaption ?? "", "").Trim();
            var previous = caption.GetPreviousContexts(Math.Clamp(settings.PreviousLines, 0, 5))
                .Select(entry => RegexPatterns.NoticePrefix().Replace(entry.TranslatedText, "").Trim())
                .Where(text => text.Length > 0 && text != current)
                .ToList();
            string original = settings.ShowOriginal ? caption.DisplayOriginalCaption ?? "" : "";

            if (current.Length == 0 && previous.Count == 0)
            {
                OVR.Overlay.HideOverlay(overlayHandle);
                lastContent = "";
                return;
            }

            string subtitleText = string.Join('\n', previous.Prepend(original).Append(current));
            string content = $"{subtitleText}|{settings.BackgroundOpacity}";
            if (content == lastContent)
                return;
            if (DateTime.UtcNow - lastUploadTime < MIN_UPLOAD_INTERVAL)
            {
                isDirty = true;
                return;
            }

            currentStep = "rendering the subtitles";
            byte[]? rgba = RenderOnUiThread(() => BuildSubtitles(original, previous, current, settings.BackgroundOpacity),
                TEXTURE_WIDTH, TEXTURE_HEIGHT);
            if (rgba == null)
            {
                Log("Rendering timed out, will retry");
                isDirty = true;
                return;
            }

            currentStep = "uploading the subtitles";
            UploadWithRetry(() => overlayHandle, rgba, TEXTURE_WIDTH, TEXTURE_HEIGHT);
            OVR.Overlay.ShowOverlay(overlayHandle);
            lastUploadTime = DateTime.UtcNow;
            bool textChanged = subtitleText != lastSubtitleText;
            lastContent = content;
            lastSubtitleText = subtitleText;
            // Only reset fade timer when new subtitle text arrives (not on background reconnects).
            if (textChanged)
            {
                lastNewTextTime = DateTime.UtcNow;
                SetAlpha(1);
            }
            else
                UpdateFade();

            textureUpdates++;
            if (textureUpdates % 100 == 0)
                Log($"{textureUpdates} subtitle updates sent");
        }

        // After a while without new speech, fade out (alpha changes are not texture uploads).
        private static void UpdateFade()
        {
            double hideAfter = Settings.HideAfterSeconds;
            if (hideAfter <= 0 || lastContent.Length == 0)
            {
                SetAlpha(1);
                return;
            }
            double fadeSeconds = (DateTime.UtcNow - lastNewTextTime).TotalSeconds - hideAfter;
            float alpha = (float)Math.Clamp(1 - fadeSeconds / FADE_DURATION.TotalSeconds, 0, 1);
            SetAlpha(alpha);
        }

        private static void SetAlpha(float alpha)
        {
            if (Math.Abs(alpha - currentAlpha) < 0.02 && !(alpha == 0 && currentAlpha != 0))
                return;
            currentAlpha = alpha;
            OVR.Overlay.SetOverlayAlpha(overlayHandle, alpha);
        }

        private static UIElement BuildSubtitles(string original, List<string> previous, string current, double backgroundOpacity)
        {
            var lines = new StackPanel();
            if (!string.IsNullOrWhiteSpace(original))
                lines.Children.Add(Line(original, 22, 0.75));
            foreach (var text in previous)
                lines.Children.Add(Line(text, 26, 0.6));
            if (current.Length > 0)
                lines.Children.Add(Line(current, 32, 1.0));

            var panel = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb((byte)(Math.Clamp(backgroundOpacity, 0, 1) * 255), 0, 0, 0)),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(20, 12, 20, 14),
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = lines
            };
            var root = new Grid { Width = TEXTURE_WIDTH, Height = TEXTURE_HEIGHT };
            root.Children.Add(panel);
            return root;
        }

        private static TextBlock Line(string text, double fontSize, double opacity)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Malgun Gothic, Yu Gothic UI, Segoe UI"),
                Foreground = Brushes.White,
                Opacity = opacity,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 2)
            };
        }

        #endregion

        #region Dashboard panel

        private static void CreateDashboardPanel()
        {
            var error = OVR.Overlay.CreateDashboardOverlay(DASHBOARD_KEY, DASHBOARD_NAME, ref dashboardHandle, ref thumbnailHandle);
            if (error != EVROverlayError.None)
            {
                // The subtitles still work without the panel.
                Log($"Cannot create the dashboard panel ({error})");
                dashboardHandle = 0;
                return;
            }
            OVR.Overlay.SetOverlayWidthInMeters(dashboardHandle, 2.0f);
            OVR.Overlay.SetOverlayInputMethod(dashboardHandle, VROverlayInputMethod.Mouse);
            var mouseScale = new HmdVector2_t { v0 = PANEL_WIDTH, v1 = PANEL_HEIGHT };
            OVR.Overlay.SetOverlayMouseScale(dashboardHandle, ref mouseScale);

            string? thumbnail = SaveThumbnail();
            if (thumbnail != null)
                OVR.Overlay.SetOverlayFromFile(thumbnailHandle, thumbnail);
            isPanelDirty = true;
            lastPanelRender = DateTime.MinValue;
        }

        private static void UpdatePanel()
        {
            if (dashboardHandle == 0 || !isPanelDirty)
                return;
            // Only redraw while the panel is open (except the first time), and not too often.
            if (lastPanelRender != DateTime.MinValue && !OVR.Overlay.IsOverlayVisible(dashboardHandle))
                return;
            if (DateTime.UtcNow - lastPanelRender < PANEL_REFRESH_INTERVAL)
                return;
            isPanelDirty = false;

            var buttons = BuildPanelButtons();
            var status = PanelStatus();
            byte[]? rgba = RenderOnUiThread(() => BuildPanel(buttons, status), PANEL_WIDTH, PANEL_HEIGHT);
            if (rgba == null)
            {
                isPanelDirty = true;
                return;
            }
            panelButtons = buttons;
            UploadWithRetry(() => dashboardHandle, rgba, PANEL_WIDTH, PANEL_HEIGHT);
            lastPanelRender = DateTime.UtcNow;
        }

        private static List<string> PanelStatus()
        {
            var transcription = Translator.Setting.Transcription;
            string listening = transcription.IsExternalStt
                ? (SpeechTranscriber.IsRunning ? SpeechTranscriber.Status : "Not listening")
                : "Using Windows LiveCaptions";
            string openAiCredit = UsageTracker.StartingBalance > 0
                ? $"{UsageTracker.FormatUSD(UsageTracker.RemainingBalance)} left"
                : $"{UsageTracker.FormatUSD(UsageTracker.TotalCost)} spent";
            string credit = transcription.IsDeepgram && (UsageTracker.DeepgramStartingBalance > 0 || UsageTracker.DeepgramTotalCost > 0)
                ? $"OpenAI {openAiCredit} · DG {(UsageTracker.DeepgramStartingBalance > 0 ? $"{UsageTracker.FormatUSD(UsageTracker.DeepgramRemainingBalance)} left" : $"{UsageTracker.FormatUSD(UsageTracker.DeepgramTotalCost)} spent")}"
                : openAiCredit;
            return [listening, $"{credit}  ·  Translating with {ApiCreditGuard.TranslationRoute}"];
        }

        private static List<PanelButton> BuildPanelButtons()
        {
            var s = Settings;
            bool isExternalStt = Translator.Setting.Transcription.IsExternalStt;
            var buttons = new List<PanelButton>
            {
                new(new Rect(24, 112, 288, 56), s.SubtitlesVisible ? "Subtitles: On" : "Subtitles: Off", s.SubtitlesVisible,
                    () => s.SubtitlesVisible = !s.SubtitlesVisible),
                new(new Rect(328, 112, 288, 56),
                    !isExternalStt ? "Listening: LiveCaptions" : SpeechTranscriber.IsRunning ? "Listening: On" : "Listening: Off",
                    isExternalStt && SpeechTranscriber.IsRunning,
                    () =>
                    {
                        if (!Translator.Setting.Transcription.IsExternalStt)
                            return;
                        if (SpeechTranscriber.IsRunning)
                            SpeechTranscriber.Stop();
                        else
                            SpeechTranscriber.Start();
                    }),
            };

            (string anchor, string label)[] anchors =
            [
                (VrOverlaySetting.ANCHOR_HEAD_SMOOTH, "Smooth"), (VrOverlaySetting.ANCHOR_HEAD, "Locked"),
                (VrOverlaySetting.ANCHOR_LEFT_HAND, "Left Hand"), (VrOverlaySetting.ANCHOR_RIGHT_HAND, "Right Hand")
            ];
            for (int i = 0; i < anchors.Length; i++)
            {
                var (anchor, label) = anchors[i];
                buttons.Add(new(new Rect(24 + i * 150, 186, 142, 48), label, s.Anchor == anchor, () => s.Anchor = anchor));
            }

            AddStepper(buttons, 24, 252, $"Distance {s.Distance:0.0} m",
                () => s.Distance = Math.Round(Math.Max(0.3, s.Distance - 0.1), 2),
                () => s.Distance = Math.Round(Math.Min(5, s.Distance + 0.1), 2));
            AddStepper(buttons, 328, 252, $"Height {s.Height:+0.00;-0.00;0} m",
                () => s.Height = Math.Round(Math.Max(-1, s.Height - 0.05), 2),
                () => s.Height = Math.Round(Math.Min(1, s.Height + 0.05), 2));
            AddStepper(buttons, 24, 318, $"Size {s.Width:0.0} m",
                () => s.Width = Math.Round(Math.Max(0.3, s.Width - 0.1), 2),
                () => s.Width = Math.Round(Math.Min(3, s.Width + 0.1), 2));

            double[] hideSteps = [0, 5, 8, 12, 20, 30];
            AddStepper(buttons, 328, 318, s.HideAfterSeconds <= 0 ? "Fade: Never" : $"Fade after {s.HideAfterSeconds:0}s",
                () =>
                {
                    double prev = hideSteps.LastOrDefault(v => v < s.HideAfterSeconds);
                    s.HideAfterSeconds = prev;
                },
                () =>
                {
                    double next = hideSteps.FirstOrDefault(v => v > s.HideAfterSeconds, s.HideAfterSeconds);
                    s.HideAfterSeconds = next;
                });
            return buttons;
        }

        // [-]  label  [+]
        private static void AddStepper(List<PanelButton> buttons, double x, double y, string label, Action decrease, Action increase)
        {
            buttons.Add(new(new Rect(x, y, 56, 48), "−", false, decrease));
            buttons.Add(new(new Rect(x + 60, y, 168, 48), label, false, null));
            buttons.Add(new(new Rect(x + 232, y, 56, 48), "+", false, increase));
        }

        private static UIElement BuildPanel(List<PanelButton> buttons, List<string> status)
        {
            var canvas = new Canvas
            {
                Width = PANEL_WIDTH,
                Height = PANEL_HEIGHT,
                Background = new SolidColorBrush(Color.FromArgb(240, 24, 25, 28))
            };
            AddText(canvas, "LiveCaptions Translator", 24, 18, 26, FontWeights.SemiBold, Brushes.White);
            AddText(canvas, status[0], 24, 56, 16, FontWeights.Normal, new SolidColorBrush(Color.FromRgb(190, 194, 200)));
            AddText(canvas, status[1], 24, 80, 16, FontWeights.Normal, new SolidColorBrush(Color.FromRgb(190, 194, 200)));

            foreach (var button in buttons)
            {
                bool isLabel = button.OnClick == null;
                var border = new Border
                {
                    Width = button.Bounds.Width,
                    Height = button.Bounds.Height,
                    CornerRadius = new CornerRadius(10),
                    Background = isLabel ? Brushes.Transparent : new SolidColorBrush(button.IsActive
                        ? Color.FromRgb(45, 127, 249)
                        : Color.FromRgb(58, 61, 66)),
                    Child = new TextBlock
                    {
                        Text = button.Label,
                        FontSize = button.Label.Length == 1 ? 28 : 19,
                        FontWeight = FontWeights.SemiBold,
                        FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                Canvas.SetLeft(border, button.Bounds.X);
                Canvas.SetTop(border, button.Bounds.Y);
                canvas.Children.Add(border);
            }
            return canvas;
        }

        private static void AddText(Canvas canvas, string text, double x, double y, double size, FontWeight weight, Brush brush)
        {
            var block = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontWeight = weight,
                Foreground = brush,
                FontFamily = new FontFamily("Segoe UI, Malgun Gothic"),
                MaxWidth = PANEL_WIDTH - 48,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, y);
            canvas.Children.Add(block);
        }

        // Dashboard tab icon.
        private static string? SaveThumbnail()
        {
            if (cachedThumbnailPath != null && System.IO.File.Exists(cachedThumbnailPath))
                return cachedThumbnailPath;
            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted)
                    return null;
                string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "livecaptions-translator-vr.png");
                dispatcher.Invoke(() =>
                {
                    var icon = new Border
                    {
                        Width = 128,
                        Height = 128,
                        CornerRadius = new CornerRadius(24),
                        Background = new SolidColorBrush(Color.FromRgb(45, 127, 249)),
                        Child = new TextBlock
                        {
                            Text = "CC",
                            FontSize = 56,
                            FontWeight = FontWeights.Bold,
                            Foreground = Brushes.White,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    icon.Measure(new Size(128, 128));
                    icon.Arrange(new Rect(0, 0, 128, 128));
                    var bitmap = new RenderTargetBitmap(128, 128, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(icon);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var file = System.IO.File.Create(path);
                    encoder.Save(file);
                }, System.Windows.Threading.DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromSeconds(3));
                cachedThumbnailPath = path;
                return path;
            }
            catch (Exception ex)
            {
                Log($"Cannot save the dashboard icon: {ex.Message}");
                return null;
            }
        }

        #endregion

        #region Rendering and upload

        // WPF can only render on the UI thread. Don't wait forever if it is busy or shutting down.
        private static byte[]? RenderOnUiThread(Func<UIElement> build, int width, int height)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return null;
            try
            {
                return dispatcher.Invoke(() => Render(build(), width, height),
                    System.Windows.Threading.DispatcherPriority.Normal, CancellationToken.None, TimeSpan.FromSeconds(3));
            }
            catch (Exception ex) when (ex is TimeoutException or TaskCanceledException or OperationCanceledException)
            {
                return null;
            }
        }

        private static byte[] Render(UIElement root, int width, int height)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();

            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);

            // Premultiplied BGRA → straight RGBA.
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                if (a > 0 && a < 255)
                {
                    r = (byte)Math.Min(255, r * 255 / a);
                    g = (byte)Math.Min(255, g * 255 / a);
                    b = (byte)Math.Min(255, b * 255 / a);
                }
                pixels[i] = r;
                pixels[i + 1] = g;
                pixels[i + 2] = b;
            }
            return pixels;
        }

        // Handles are read after a reconnect, which replaces them.
        private static void UploadWithRetry(Func<ulong> handle, byte[] rgba, int width, int height)
        {
            if (uploadsSinceConnect >= UPLOADS_PER_CONNECTION)
                Reconnect();
            var error = Upload(handle(), rgba, width, height);
            if (error != EVROverlayError.None)
            {
                // A failed upload leaves the old picture on screen: reconnect right away and retry.
                Log($"Texture upload failed ({error}) after {uploadsSinceConnect} uploads, reconnecting");
                Reconnect();
                error = Upload(handle(), rgba, width, height);
                if (error != EVROverlayError.None)
                    throw new InvalidOperationException($"Texture upload failed ({error}).");
            }
            uploadsSinceConnect++;
        }

        private static EVROverlayError Upload(ulong handle, byte[] rgba, int width, int height)
        {
            if (handle == 0)
                return EVROverlayError.None;
            var pinned = GCHandle.Alloc(rgba, GCHandleType.Pinned);
            try
            {
                return OVR.Overlay.SetOverlayRaw(handle, pinned.AddrOfPinnedObject(), (uint)width, (uint)height, 4);
            }
            finally
            {
                pinned.Free();
            }
        }

        #endregion

        private static void Log(string message)
        {
            try
            {
                string path = System.IO.Path.Combine(AppContext.BaseDirectory, LOG_FILE);
                if (System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 1_000_000)
                    System.IO.File.Delete(path);
                System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            catch (System.IO.IOException) { }
        }
    }
}
