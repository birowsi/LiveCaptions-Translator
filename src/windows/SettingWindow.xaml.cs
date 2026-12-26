using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = Wpf.Ui.Controls.TextBlock;
using ComboBox = System.Windows.Controls.ComboBox;

namespace LiveCaptionsTranslator
{
    public partial class SettingWindow : FluentWindow
    {
        private System.Windows.Controls.Button currentSelected;
        private Dictionary<string, FrameworkElement> sectionReferences;
        private bool isInitializing = true;

        public SettingWindow()
        {
            InitializeComponent();
            ApplicationThemeManager.ApplySystemTheme();
            DataContext = Translator.Setting;

            Loaded += (sender, args) =>
            {
                SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, true);
                Initialize();
                SelectButton(PromptButton);
            };
        }

        private void Initialize()
        {
            isInitializing = true;
            try
            {
                sectionReferences = new Dictionary<string, FrameworkElement>
                {
                    { "General", ContentPanel },
                    { "Prompt", PromptSection }
                };

                foreach (var apiName in TranslateAPI.TRANSLATE_FUNCTIONS.Keys.Where(apiName =>
                             !TranslateAPI.NO_CONFIG_APIS.Contains(apiName)))
                {
                    sectionReferences[apiName] = FindName($"{apiName}Section") as StackPanel;
                    SwitchConfig(apiName, Translator.Setting.ConfigIndices[apiName]);
                }

                InitializeTranscriptionAndUsage();
            }
            finally
            {
                isInitializing = false;
            }
        }

        private void InitializeTranscriptionAndUsage()
        {
            sectionReferences["SpeechRecognition"] = SpeechRecognitionSection;
            sectionReferences["Usage"] = UsageSection;
            sectionReferences["VrOverlay"] = VrOverlaySection;

            VrAnchorBox.ItemsSource = VrOverlaySetting.Anchors;
            VrAnchorBox.SelectedItem = Translator.Setting.VrOverlay.Anchor;
            Action onVrStatusChanged = () => Dispatcher.BeginInvoke(new Action(
                () => VrOverlayStatusText.Text = $"Status: {VrSubtitleOverlay.Status}"));
            VrSubtitleOverlay.StatusChanged += onVrStatusChanged;
            Closed += (sender, args) => VrSubtitleOverlay.StatusChanged -= onVrStatusChanged;
            VrOverlayStatusText.Text = $"Status: {VrSubtitleOverlay.Status}";

            TranscriptionSourceBox.ItemsSource = TranscriptionSetting.Sources;
            TranscriptionSourceBox.SelectedItem = Translator.Setting.Transcription.Source;
            appliedAudioApp = Translator.Setting.Transcription.AudioApp.Trim();
            appliedDeepgramModel = Translator.Setting.Transcription.DeepgramModel.Trim();
            TranscriptionModelBox.ItemsSource = TranscriptionSetting.Models;
            TranscriptionModelBox.SelectedItem = Translator.Setting.Transcription.Model;
            TranscriptionDelayBox.ItemsSource = TranscriptionSetting.Delays;
            TranscriptionDelayBox.SelectedItem = Translator.Setting.Transcription.Delay;
            DeepgramModelBox.ItemsSource = TranscriptionSetting.DeepgramModels;
            DeepgramModelBox.Text = Translator.Setting.Transcription.DeepgramModel;
            // Apply a new model right away instead of waiting for the next restart.
            TranscriptionModelBox.SelectionChanged += (sender, args) => OpenAITranscriber.Restart();
            TranscriptionDelayBox.SelectionChanged += (sender, args) => OpenAITranscriber.Restart();

            GPTModelComboBox.ItemsSource = GPTConfig.SuggestedModels;
            GPTReasoningEffortBox.ItemsSource = GPTConfig.ReasoningEfforts;
            if (Translator.Setting["GPT"] is GPTConfig gptConfig)
            {
                if (!GPTConfig.ReasoningEfforts.Contains(gptConfig.ReasoningEffort))
                    gptConfig.ReasoningEffort = "none";
                GPTModelComboBox.Text = gptConfig.ModelName;
                GPTReasoningEffortBox.SelectedItem = gptConfig.ReasoningEffort;
            }

            StartingBalanceBox.Value = UsageTracker.StartingBalance;
            DeepgramStartingBalanceBox.Value = UsageTracker.DeepgramStartingBalance;

            Action onStatusChanged = () => Dispatcher.BeginInvoke(new Action(UpdateTranscriptionStatus));
            Action onUsageChanged = () => Dispatcher.BeginInvoke(new Action(UpdateUsage));
            SpeechTranscriber.StatusChanged += onStatusChanged;
            UsageTracker.Changed += onUsageChanged;
            ApiCreditGuard.Changed += onUsageChanged;
            Closed += (sender, args) =>
            {
                SpeechTranscriber.StatusChanged -= onStatusChanged;
                UsageTracker.Changed -= onUsageChanged;
                ApiCreditGuard.Changed -= onUsageChanged;
            };

            UpdateTranscriptionProviderVisibility();
            UpdateTranscriptionStatus();
            UpdateUsage();
        }

        private void UpdateTranscriptionProviderVisibility()
        {
            bool isDeepgram = Translator.Setting.Transcription.IsDeepgram;
            OpenAIApiKeyPanel.Visibility = isDeepgram ? Visibility.Collapsed : Visibility.Visible;
            OpenAIModelRow.Visibility = isDeepgram ? Visibility.Collapsed : Visibility.Visible;
            OpenAIContextPanel.Visibility = isDeepgram ? Visibility.Collapsed : Visibility.Visible;
            OpenAIVadPanel.Visibility = isDeepgram ? Visibility.Collapsed : Visibility.Visible;

            DeepgramApiKeyPanel.Visibility = isDeepgram ? Visibility.Visible : Visibility.Collapsed;
            DeepgramModelRow.Visibility = isDeepgram ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ContextCount_ValueChanged(object sender, NumberBoxValueChangedEventArgs args)
        {
            if (Translator.Setting != null && Translator.Setting.DisplaySentences > Translator.Setting.NumContexts)
            {
                Translator.Setting.DisplaySentences = Translator.Setting.NumContexts;
                Translator.Caption?.OnPropertyChanged("DisplayLogCards");
                Translator.Caption?.OnPropertyChanged("DisplayPreviousTranslations");
                Translator.Caption?.OnPropertyChanged("OverlayPreviousTranslation");
            }
        }

        private void UpdateTranscriptionStatus()
        {
            TranscriptionStatusText.Text = Translator.Setting.Transcription.IsExternalStt
                ? $"Status: {(SpeechTranscriber.IsRunning ? SpeechTranscriber.Status : "Stopped (press the microphone button on the main window)")}"
                : "Status: using Windows LiveCaptions.";
        }

        private void UpdateUsage()
        {
            var usage = UsageTracker.Snapshot();
            string remaining = usage.StartingBalance > 0
                ? $"  ·  Remaining {UsageTracker.FormatUSD(usage.StartingBalance - usage.TotalCost)} of {UsageTracker.FormatUSD(usage.StartingBalance)}"
                : "";
            UsageSummaryText.Text = $"Spent {UsageTracker.FormatUSD(usage.TotalCost)}{remaining}";
            UsageDetailText.Text =
                $"Since {usage.Since:yyyy-MM-dd HH:mm}  ·  This session {UsageTracker.FormatUSD(UsageTracker.SessionCost)}\n" +
                $"Speech recognition: {UsageTracker.FormatUSD(usage.TranscriptionCost)} ({usage.TranscriptionSeconds / 60:0.0} min of audio)\n" +
                $"Translation: {UsageTracker.FormatUSD(usage.TranslationCost)} ({usage.Requests:N0} requests, " +
                $"{usage.InputTokens:N0} input tokens of which {usage.CachedInputTokens:N0} cached, {usage.OutputTokens:N0} output tokens)" +
                (usage.HasUnpricedUsage ? "\nSome usage was from a model with an unknown price and is not included." : "");

            CreditRouteText.Text = ApiCreditGuard.IsApiCreditExhausted
                ? $"API credit used up. Translating with: {ApiCreditGuard.TranslationRoute}. " +
                  "After topping up, set the balance or reset the counter to use the API again."
                : $"Translating with: {ApiCreditGuard.TranslationRoute}. " +
                  (ApiCreditGuard.IsEnabled
                      ? "Fallback when credit runs out: Google & Windows LiveCaptions."
                      : "Credit fallback is off.");

            string dgRemaining = usage.DeepgramStartingBalance > 0
                ? $"  ·  Remaining {UsageTracker.FormatUSD(usage.DeepgramStartingBalance - usage.DeepgramCost)} of {UsageTracker.FormatUSD(usage.DeepgramStartingBalance)}"
                : "";
            DeepgramUsageSummaryText.Text = $"Spent {UsageTracker.FormatUSD(usage.DeepgramCost)}{dgRemaining}";
            DeepgramUsageDetailText.Text =
                $"Since {usage.DeepgramSince:yyyy-MM-dd HH:mm}  ·  This session {UsageTracker.FormatUSD(UsageTracker.DeepgramSessionCost)}\n" +
                $"Streamed audio: {usage.DeepgramSeconds / 60:0.0} min" +
                (usage.DeepgramHasUnpricedUsage ? "\nSome usage was from a model with an unknown price and is not included." : "");
        }

        private void TranscriptionSourceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing || e.AddedItems.Count == 0 || e.AddedItems[0] is not string source)
                return;
            var transcription = Translator.Setting.Transcription;
            if (transcription.Source != source)
                transcription.Source = source;

            UpdateTranscriptionProviderVisibility();

            // Only switch when the running source differs from the selection.
            bool needsSwitch = !Translator.IsSwitchingSource &&
                               (transcription.IsExternalStt ? !SpeechTranscriber.IsRunning : Translator.Window == null);
            if (needsSwitch)
                Task.Run(Translator.ApplyCaptionSource);
            (App.Current.MainWindow as MainWindow)?.UpdateListenButton();
            UpdateTranscriptionStatus();
        }

        private string? appliedDeepgramModel = null;

        private void DeepgramModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0 && e.AddedItems[0] is string model)
            {
                Translator.Setting.Transcription.DeepgramModel = model;
                ApplyDeepgramModel();
            }
        }

        private void DeepgramModelBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyDeepgramModel();
        }

        private void ApplyDeepgramModel()
        {
            string model = Translator.Setting.Transcription.DeepgramModel.Trim();
            if (model == appliedDeepgramModel)
                return;
            appliedDeepgramModel = model;
            if (Translator.Setting.Transcription.IsDeepgram)
                DeepgramTranscriber.Restart();
        }

        // Apps that have a window, as candidates for listening to one app only.
        private void AudioAppBox_DropDownOpened(object sender, EventArgs e)
        {
            string current = AudioAppBox.Text;
            var processes = Process.GetProcesses();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in processes)
                {
                    try
                    {
                        if (p.Id != Environment.ProcessId && p.MainWindowHandle != IntPtr.Zero)
                            names.Add(p.ProcessName);
                    }
                    catch (Exception) { }
                }
            }
            finally
            {
                foreach (var p in processes)
                    p.Dispose();
            }
            AudioAppBox.ItemsSource = names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();
            AudioAppBox.Text = current;
        }

        private void AudioAppBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0 && e.AddedItems[0] is string name)
            {
                Translator.Setting.Transcription.AudioApp = name;
                ApplyAudioApp();
            }
        }

        private void AudioAppBox_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyAudioApp();
        }

        private string? appliedAudioApp = null;

        // Restart listening only when the app actually changed.
        private void ApplyAudioApp()
        {
            string audioApp = Translator.Setting.Transcription.AudioApp.Trim();
            if (audioApp == appliedAudioApp)
                return;
            appliedAudioApp = audioApp;
            SpeechTranscriber.Restart();
        }

        private void SetBalanceButton_Click(object sender, RoutedEventArgs e)
        {
            UsageTracker.SetStartingBalance(StartingBalanceBox.Value ?? 0);
            ApiCreditGuard.Reset();
        }

        private void ResetUsageButton_Click(object sender, RoutedEventArgs e)
        {
            var result = System.Windows.MessageBox.Show(this,
                "Reset the spent counter to zero? Use this after topping up your credit.",
                "Reset Counter", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
            if (result == System.Windows.MessageBoxResult.OK)
            {
                UsageTracker.Reset(StartingBalanceBox.Value ?? UsageTracker.StartingBalance);
                ApiCreditGuard.Reset();
            }
        }

        private void DeepgramSetBalanceButton_Click(object sender, RoutedEventArgs e)
        {
            UsageTracker.SetDeepgramStartingBalance(DeepgramStartingBalanceBox.Value ?? 0);
        }

        private void DeepgramResetUsageButton_Click(object sender, RoutedEventArgs e)
        {
            var result = System.Windows.MessageBox.Show(this,
                "Reset Deepgram's spent counter to zero and use the balance entered above?",
                "Reset Deepgram Counter", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
            if (result == System.Windows.MessageBoxResult.OK)
            {
                UsageTracker.ResetDeepgram(DeepgramStartingBalanceBox.Value ?? UsageTracker.DeepgramStartingBalance);
            }
        }

        private async void DeepgramSyncBalanceButton_Click(object sender, RoutedEventArgs e)
        {
            DeepgramSyncBalanceButton.IsEnabled = false;
            try
            {
                double balance = await DeepgramTranscriber.FetchBalanceAsync();
                UsageTracker.ResetDeepgram(balance);
                DeepgramStartingBalanceBox.Value = Math.Round(balance, 4);
                System.Windows.MessageBox.Show(this,
                    $"Synced Deepgram balance: {UsageTracker.FormatUSD(balance)}.",
                    "Sync Deepgram Balance", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, ex.Message, "Sync Deepgram Balance",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            finally
            {
                DeepgramSyncBalanceButton.IsEnabled = true;
            }
        }

        private async void GPTLoadModelsButton_Click(object sender, RoutedEventArgs e)
        {
            var (apiKey, keyError) = TranslateAPI.ResolveOpenAIApiKey();
            if (apiKey == null)
            {
                System.Windows.MessageBox.Show(this, keyError, "Load Models",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            GPTLoadModelsButton.IsEnabled = false;
            try
            {
                string current = (Translator.Setting["GPT"] as GPTConfig)?.ModelName ?? GPTConfig.DEFAULT_MODEL;
                var models = await ModelsApiService.FetchOpenAIModelsAsync(apiKey);
                GPTModelComboBox.ItemsSource = models;
                GPTModelComboBox.Text = current;
                System.Windows.MessageBox.Show(this, $"Loaded {models.Count} model(s).", "Load Models",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show(this, $"Unable to load models: {ex.Message}", "Load Models",
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            finally
            {
                GPTLoadModelsButton.IsEnabled = true;
            }
        }

        private void OpenLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            e.Handled = true;
        }

        private void NewButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                string apiName = button.Tag as string;
                var configs = Translator.Setting.Configs[apiName];
                var configIndex = Translator.Setting.ConfigIndices[apiName];

                var type = Type.GetType($"LiveCaptionsTranslator.models.{apiName}Config");
                var config = Activator.CreateInstance(type) as TranslateAPIConfig;
                configs.Insert(configIndex + 1, config);
                SwitchConfig(apiName, configIndex + 1);

                Translator.Setting.OnPropertyChanged("Configs");
            }
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                string apiName = button.Tag as string;
                var configs = Translator.Setting.Configs[apiName];
                var configIndex = Translator.Setting.ConfigIndices[apiName];

                if (configs.Count <= 1)
                {
                    (FindName($"{apiName}DeleteFlyout") as Flyout)?.Show();
                    return;
                }
                configs.RemoveAt(configIndex);
                SwitchConfig(apiName, Math.Max(0, Math.Min(configs.Count - 1, configIndex)));

                Translator.Setting.OnPropertyChanged("Configs");
            }
        }

        private void PriorButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                string apiName = button.Tag as string;
                var configIndex = Translator.Setting.ConfigIndices[apiName];
                SwitchConfig(apiName, configIndex - 1);
            }
        }

        private void NextButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button)
            {
                string apiName = button.Tag as string;
                var configIndex = Translator.Setting.ConfigIndices[apiName];
                SwitchConfig(apiName, configIndex + 1);
            }
        }

        private void NavigationButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button button)
            {
                SelectButton(button);
                string targetSection = button.Tag.ToString();
                if (sectionReferences.TryGetValue(targetSection, out FrameworkElement element))
                    element.BringIntoView();
            }
        }

        private void OpenAIAPIUrlInfo_MouseEnter(object sender, MouseEventArgs e)
        {
            OpenAIAPIUrlInfoFlyout.Show();
        }

        private void OpenAIAPIUrlInfo_MouseLeave(object sender, MouseEventArgs e)
        {
            OpenAIAPIUrlInfoFlyout.Hide();
        }

        private void OllamaAPIUrlInfo_MouseEnter(object sender, MouseEventArgs e)
        {
            OllamaAPIUrlInfoFlyout.Show();
        }

        private void OllamaAPIUrlInfo_MouseLeave(object sender, MouseEventArgs e)
        {
            OllamaAPIUrlInfoFlyout.Hide();
        }

        private void LMStudioAPIUrlInfo_MouseEnter(object sender, MouseEventArgs e)
        {
            LMStudioAPIUrlInfoFlyout.Show();
        }

        private void LMStudioAPIUrlInfo_MouseLeave(object sender, MouseEventArgs e)
        {
            LMStudioAPIUrlInfoFlyout.Hide();
        }

        private async void LoadModelsButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string apiName && apiName == "LMStudio")
            {
                string baseUrl = (Translator.Setting["LMStudio"] as LMStudioConfig)?.ApiUrl ?? "";

                if (string.IsNullOrWhiteSpace(baseUrl))
                {
                    System.Windows.MessageBox.Show("Please set the API URL first.", "Load Models", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return;
                }

                button.IsEnabled = false;
                try
                {
                    var models = await ModelsApiService.FetchModelsAsync(apiName, baseUrl);
                    var comboBox = FindName($"{apiName}ModelComboBox") as ComboBox;
                    if (comboBox != null)
                    {
                        comboBox.ItemsSource = models;
                        if (models.Count > 0)
                            System.Windows.MessageBox.Show($"Loaded {models.Count} model(s).", "Load Models", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                        else
                            System.Windows.MessageBox.Show("No models found or unable to connect. Check that the server is running.", "Load Models", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    }
                }
                finally
                {
                    button.IsEnabled = true;
                }
            }
        }

        private void LMStudioModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.AddedItems.Count > 0 && e.AddedItems[0] is ModelsApiService.ModelInfo mi)
            {
                var config = Translator.Setting["LMStudio"] as LMStudioConfig;
                if (config != null)
                {
                    config.ModelName = mi.Id;
                    if (sender is ComboBox cb)
                        cb.Text = mi.Id;
                }
            }
        }

        private void SwitchConfig(string apiName, int index)
        {
            if (index < 0 || index >= Translator.Setting.Configs[apiName].Count)
                return;

            if (Translator.Setting.ConfigIndices[apiName] != index)
                Translator.Setting.ConfigIndices[apiName] = index;

            if (FindName($"{apiName}Index") is TextBlock indexTextBlock)
            {
                int total = Translator.Setting.Configs[apiName].Count;
                indexTextBlock.Text = $"{index + 1}/{total}";
            }
            Translator.Setting.OnPropertyChanged(null);
        }

        private void SelectButton(System.Windows.Controls.Button button)
        {
            if (currentSelected != null)
                currentSelected.Background = new SolidColorBrush(Colors.Transparent);
            button.Background = (Brush)FindResource("ControlFillColorSecondaryBrush");
            currentSelected = button;
        }
    }
}
