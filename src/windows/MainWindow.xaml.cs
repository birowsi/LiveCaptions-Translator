using System.Diagnostics;
using System.Reflection;
using System.Windows;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.utils;
using LiveCaptionsTranslator.Utils;
using Button = Wpf.Ui.Controls.Button;

namespace LiveCaptionsTranslator
{
    public partial class MainWindow : FluentWindow
    {
        public OverlayWindow? OverlayWindow { get; set; } = null;
        public bool IsAutoHeight { get; set; } = true;

        public MainWindow()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();

            Loaded += (s, e) =>
            {
                SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
                RootNavigation.Navigate(typeof(CaptionPage));
                IsAutoHeight = true;
                CheckForFirstUse();
                CheckForUpdates();
            };

            double screenWidth = SystemParameters.PrimaryScreenWidth;
            double screenHeight = SystemParameters.PrimaryScreenHeight;

            var windowState = WindowHandler.LoadState(this, Translator.Setting);
            if (!WindowHandler.IsOnScreen(windowState))
            {
                WindowHandler.RestoreState(this, new Rect(
                    (screenWidth - 775) / 2, screenHeight * 3 / 4 - 167, 775, 167));
            }
            else
                WindowHandler.RestoreState(this, windowState);

            ToggleTopmost(Translator.Setting.MainWindow.Topmost);
            ShowLogCard(Translator.Setting.MainWindow.CaptionLogEnabled);

            SpeechTranscriber.StatusChanged += () => Dispatcher.BeginInvoke(new Action(UpdateListenButton));
            Translator.Setting.Transcription.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == "Source")
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        UpdateListenButton();
                        UpdateUsageText();
                    }));
            };
            UsageTracker.Changed += () => Dispatcher.BeginInvoke(new Action(UpdateUsageText));
            ApiCreditGuard.Changed += () => Dispatcher.BeginInvoke(new Action(UpdateUsageText));
            UpdateListenButton();
            UpdateUsageText();
        }

        private void ListenButton_Click(object sender, RoutedEventArgs e)
        {
            if (SpeechTranscriber.IsRunning)
                SpeechTranscriber.Stop();
            else
                SpeechTranscriber.Start();
            UpdateListenButton();
        }

        public void UpdateListenButton()
        {
            var transcription = Translator.Setting.Transcription;
            bool isExternalStt = transcription.IsExternalStt;
            ListenButton.Visibility = isExternalStt ? Visibility.Visible : Visibility.Collapsed;
            if (ListenButton.Icon is SymbolIcon icon)
            {
                icon.Symbol = SpeechTranscriber.IsRunning ? SymbolRegular.Mic16 : SymbolRegular.MicOff16;
                icon.Filled = SpeechTranscriber.IsRunning;
            }
            ListenButton.ToolTip = SpeechTranscriber.IsRunning
                ? $"Stop Listening ({SpeechTranscriber.Status})"
                : $"Start Listening ({transcription.Source} Speech Recognition)";
        }

        private void UpdateUsageText()
        {
            var usage = UsageTracker.Snapshot();
            bool hasOpenAI = usage.TotalCost > 0 || usage.StartingBalance > 0;
            bool showDeepgram = Translator.Setting.Transcription.IsDeepgram &&
                                (usage.DeepgramCost > 0 || usage.DeepgramStartingBalance > 0);
            if (!showDeepgram && !hasOpenAI && (usage.DeepgramCost > 0 || usage.DeepgramStartingBalance > 0))
                showDeepgram = true;

            UsageText.Visibility = (hasOpenAI || showDeepgram) ? Visibility.Visible : Visibility.Collapsed;

            var parts = new List<string>();
            if (hasOpenAI)
            {
                string openAiText = usage.StartingBalance > 0
                    ? $"{UsageTracker.FormatUSD(usage.StartingBalance - usage.TotalCost)} left"
                    : UsageTracker.FormatUSD(usage.TotalCost);
                parts.Add(showDeepgram ? $"OpenAI {openAiText}" : openAiText);
            }
            if (showDeepgram)
            {
                string dgText = usage.DeepgramStartingBalance > 0
                    ? $"{UsageTracker.FormatUSD(usage.DeepgramStartingBalance - usage.DeepgramCost)} left"
                    : UsageTracker.FormatUSD(usage.DeepgramCost);
                parts.Add($"DG {dgText}");
            }
            // Show which fallback translates once the API credit is used up.
            if (ApiCreditGuard.TranslationRoute != ApiCreditGuard.ROUTE_API)
                parts.Add(ApiCreditGuard.TranslationRoute);

            UsageText.Text = string.Join(" · ", parts);

            var tooltipLines = new List<string>();
            if (hasOpenAI)
            {
                tooltipLines.Add(
                    $"OpenAI: spent {UsageTracker.FormatUSD(usage.TotalCost)} since {usage.Since:yyyy-MM-dd} " +
                    $"(this session {UsageTracker.FormatUSD(UsageTracker.SessionCost)})\n" +
                    $"  STT {UsageTracker.FormatUSD(usage.TranscriptionCost)} · " +
                    $"Translation {UsageTracker.FormatUSD(usage.TranslationCost)}");
            }
            if (usage.DeepgramCost > 0 || usage.DeepgramStartingBalance > 0 || Translator.Setting.Transcription.IsDeepgram)
            {
                string dgRem = usage.DeepgramStartingBalance > 0
                    ? $" · {UsageTracker.FormatUSD(usage.DeepgramStartingBalance - usage.DeepgramCost)} left"
                    : "";
                tooltipLines.Add(
                    $"Deepgram: spent {UsageTracker.FormatUSD(usage.DeepgramCost)}{dgRem} " +
                    $"({usage.DeepgramSeconds / 60:0.0} min, this session {UsageTracker.FormatUSD(UsageTracker.DeepgramSessionCost)})");
            }
            UsageText.ToolTip = string.Join("\n", tooltipLines);
        }

        private void TopmostButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleTopmost(!this.Topmost);
        }

        private void OverlayModeButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var symbolIcon = button?.Icon as SymbolIcon;

            if (OverlayWindow == null)
            {
                symbolIcon.Symbol = SymbolRegular.ClosedCaption24;
                symbolIcon.Filled = true;

                OverlayWindow = new OverlayWindow();
                OverlayWindow.SizeChanged +=
                    (s, e) => WindowHandler.SaveState(OverlayWindow, Translator.Setting);
                OverlayWindow.LocationChanged +=
                    (s, e) => WindowHandler.SaveState(OverlayWindow, Translator.Setting);

                double screenWidth = SystemParameters.PrimaryScreenWidth;
                double screenHeight = SystemParameters.PrimaryScreenHeight;

                var windowState = WindowHandler.LoadState(OverlayWindow, Translator.Setting);
                if (!WindowHandler.IsOnScreen(windowState))
                {
                    WindowHandler.RestoreState(OverlayWindow, new Rect(
                        (screenWidth - 650) / 2, screenHeight * 5 / 6 - 135, 650, 135));
                }
                else
                    WindowHandler.RestoreState(OverlayWindow, windowState);

                OverlayWindow.Show();
            }
            else
            {
                symbolIcon.Symbol = SymbolRegular.ClosedCaptionOff24;
                symbolIcon.Filled = false;

                switch (OverlayWindow.OnlyMode)
                {
                    case CaptionVisible.TranslationOnly:
                        OverlayWindow.OnlyMode = CaptionVisible.SubtitleOnly;
                        OverlayWindow.OnlyMode = CaptionVisible.Both;
                        break;
                    case CaptionVisible.SubtitleOnly:
                        OverlayWindow.OnlyMode = CaptionVisible.Both;
                        break;
                }

                OverlayWindow.Close();
                OverlayWindow = null;
            }
        }

        private void LogOnlyButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var symbolIcon = button?.Icon as SymbolIcon;

            if (Translator.LogOnlyFlag)
            {
                Translator.LogOnlyFlag = false;
                symbolIcon.Filled = false;
            }
            else
            {
                Translator.LogOnlyFlag = true;
                symbolIcon.Filled = true;
            }

            Translator.ClearContexts();
        }

        private void CaptionLogButton_Click(object sender, RoutedEventArgs e)
        {
            Translator.Setting.MainWindow.CaptionLogEnabled = !Translator.Setting.MainWindow.CaptionLogEnabled;
            ShowLogCard(Translator.Setting.MainWindow.CaptionLogEnabled);
            Translator.Caption.OnPropertyChanged("DisplayPreviousTranslations");
            CaptionPage.Instance?.AutoHeight(fitToContent: true);
        }

        private void MainWindow_LocationChanged(object sender, EventArgs e)
        {
            var window = sender as Window;
            WindowHandler.SaveState(window, Translator.Setting);
        }

        private void MainWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            MainWindow_LocationChanged(sender, e);
            IsAutoHeight = false;
        }

        public void ToggleTopmost(bool enabled)
        {
            var button = TopmostButton as Button;
            var symbolIcon = button?.Icon as SymbolIcon;
            symbolIcon.Filled = enabled;
            this.Topmost = enabled;
            Translator.Setting.MainWindow.Topmost = enabled;
        }

        private void CheckForFirstUse()
        {
            if (!Translator.FirstUseFlag)
                return;

            RootNavigation.Navigate(typeof(SettingPage));
            if (Translator.Window != null)
                LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);

            Dispatcher.InvokeAsync(() =>
            {
                var welcomeWindow = new WelcomeWindow
                {
                    Owner = this
                };
                welcomeWindow.Show();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private async Task CheckForUpdates()
        {
            if (Translator.FirstUseFlag)
                return;

            string latestVersion = string.Empty;
            try
            {
                latestVersion = await UpdateUtil.GetLatestVersion();
            }
            catch (Exception ex)
            {
                SnackbarHost.Show("[ERROR] Update Check Failed.", ex.Message, SnackbarType.Error,
                    timeout: 2, closeButton: true);

                return;
            }

            var currentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString();
            var ignoredVersion = Translator.Setting.IgnoredUpdateVersion;
            if (!string.IsNullOrEmpty(ignoredVersion) && ignoredVersion == latestVersion)
                return;
            if (!string.IsNullOrEmpty(latestVersion) && latestVersion != currentVersion)
            {
                var dialog = new Wpf.Ui.Controls.MessageBox
                {
                    Title = "New Version Available",
                    Content = $"A new version has been detected: {latestVersion}\n" +
                              $"Current version: {currentVersion}\n" +
                              $"Please visit GitHub to download the latest release.",
                    PrimaryButtonText = "Update",
                    CloseButtonText = "Ignore this version"
                };
                var result = await dialog.ShowDialogAsync();

                if (result == Wpf.Ui.Controls.MessageBoxResult.Primary)
                {
                    var url = UpdateUtil.GitHubReleasesUrl;
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = url,
                            UseShellExecute = true
                        });
                    }
                    catch (Exception ex)
                    {
                        SnackbarHost.Show("[ERROR] Open Browser Failed.", ex.Message, SnackbarType.Error,
                            timeout: 2, closeButton: true);
                    }
                }
                else
                    Translator.Setting.IgnoredUpdateVersion = latestVersion;
            }
        }

        public void ShowLogCard(bool enabled)
        {
            if (CaptionLogButton.Icon is SymbolIcon icon)
            {
                if (enabled)
                    icon.Symbol = SymbolRegular.History24;
                else
                    icon.Symbol = SymbolRegular.HistoryDismiss24;
                CaptionPage.Instance?.CollapseTranslatedCaption(enabled);
            }
        }

        public void AutoHeightAdjust(int minHeight = -1, int maxHeight = -1)
        {
            if (minHeight > 0 && Height < minHeight)
            {
                Height = minHeight;
                IsAutoHeight = true;
            }

            if (IsAutoHeight && maxHeight > 0 && Height > maxHeight)
                Height = maxHeight;
        }
    }
}