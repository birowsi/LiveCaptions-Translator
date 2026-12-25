using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Automation;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    public static class Translator
    {
        private static AutomationElement? window = null;
        private static Caption? caption = null;
        private static Setting? setting = null;

        // `KeepOriginal`: the line is already in the target language, so it is shown as it is.
        private record PendingLine(string Text, bool KeepOriginal = false);
        private static readonly ConcurrentQueue<PendingLine> pendingTextQueue = new();
        // Recent lines from OpenAI speech recognition, for the overlay history.
        private static readonly Queue<string> recentTranscripts = new();
        private static readonly TranslationTaskQueue translationTaskQueue = new();
        private static readonly object sourceSwitchLock = new();
        private static TranslationHistoryEntry? lastSessionTranslation = null;

        public static AutomationElement? Window
        {
            get => window;
            set => window = value;
        }
        public static Caption? Caption => caption;
        public static Setting? Setting => setting;

        public static bool LogOnlyFlag { get; set; } = false;
        private static volatile bool isSwitchingSource = false;
        private static volatile bool isPrewarmingLiveCaptions = false;

        public static bool IsSwitchingSource => isSwitchingSource;
        public static bool FirstUseFlag { get; set; } = false;

        public static event Action? TranslationLogged;

        static Translator()
        {
            if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), models.Setting.FILENAME)))
                FirstUseFlag = true;

            caption = Caption.GetInstance();
            setting = Setting.Load();

            // LiveCaptions is only needed when it is the caption source.
            if (!setting.Transcription.IsExternalStt)
                window = StartLiveCaptions();
        }

        private static AutomationElement StartLiveCaptions()
        {
            var liveCaptions = LiveCaptionsHandler.LaunchLiveCaptions();
            LiveCaptionsHandler.FixLiveCaptions(liveCaptions);
            LiveCaptionsHandler.HideLiveCaptions(liveCaptions);
            return liveCaptions;
        }

        /// <summary>
        /// Switches between Windows LiveCaptions and OpenAI speech recognition
        /// according to `Setting.Transcription.Source`.
        /// </summary>
        public static void ApplyCaptionSource()
        {
            lock (sourceSwitchLock)
            {
                isSwitchingSource = true;
                try
                {
                    ApplyCaptionSourceCore();
                }
                finally
                {
                    isSwitchingSource = false;
                }
            }
        }

        private static void ApplyCaptionSourceCore()
        {
            ClearContexts();
            if (Setting.Transcription.IsExternalStt)
            {
                var liveCaptions = Window;
                Window = null;
                if (liveCaptions != null)
                {
                    try
                    {
                        LiveCaptionsHandler.RestoreLiveCaptions(liveCaptions);
                        LiveCaptionsHandler.KillLiveCaptions(liveCaptions);
                    }
                    catch (Exception) { }
                }
                SpeechTranscriber.Start();
            }
            else
            {
                SpeechTranscriber.Stop();
                if (Window == null)
                    Window = StartLiveCaptions();
            }
        }

        /// <summary>
        /// Starts LiveCaptions hidden in the background while OpenAI speech recognition is still running,
        /// so that switching to it later is instant.
        /// </summary>
        public static void PrewarmLiveCaptions()
        {
            if (Window != null || isPrewarmingLiveCaptions || isSwitchingSource)
                return;
            isPrewarmingLiveCaptions = true;
            Task.Run(() =>
            {
                try
                {
                    var liveCaptions = StartLiveCaptions();
                    if (Window == null)
                        Window = liveCaptions;
                }
                catch (Exception) { }
                finally
                {
                    isPrewarmingLiveCaptions = false;
                }
            });
        }

        /// <summary>
        /// The OpenAI API credit is used up: continue with Windows LiveCaptions.
        /// </summary>
        public static void SwitchToLiveCaptionsForCredit()
        {
            lock (sourceSwitchLock)
            {
                if (!Setting.Transcription.IsOpenAI)
                    return;
                // Wait for a prewarm in progress instead of launching LiveCaptions twice.
                while (isPrewarmingLiveCaptions)
                    Thread.Sleep(100);
                isSwitchingSource = true;
                try
                {
                    Setting.Transcription.Source = TranscriptionSetting.SOURCE_LIVECAPTIONS;
                    ApplyCaptionSourceCore();
                    ShowNotice("[WARNING] OpenAI API credit is used up. Switched to Windows LiveCaptions.");
                }
                finally
                {
                    isSwitchingSource = false;
                }
            }
        }

        /// <summary>
        /// A finished sentence from OpenAI speech recognition: display it and queue it for translation.
        /// </summary>
        public static void SubmitTranscript(string text, string? detectedLanguage = null)
        {
            Caption.OriginalCaption = text;
            Caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(text, TextUtil.VERYLONG_THRESHOLD);
            Caption.OverlayOriginalCaption = WithRecentTranscripts(text);
            lock (recentTranscripts)
            {
                if (recentTranscripts.Count >= Caption.MAX_CONTEXTS)
                    recentTranscripts.Dequeue();
                recentTranscripts.Enqueue(text);
            }
            // Don't translate (or pay for) what is already in the target language, e.g. Korean for a Korean user.
            pendingTextQueue.Enqueue(new PendingLine(text,
                TextUtil.IsInLanguage(text, detectedLanguage, Setting.TargetLanguage)));
        }

        /// <summary>
        /// Text of a sentence that is still being recognized. Displayed only, not translated.
        /// </summary>
        public static void ShowPartialTranscript(string text)
        {
            Caption.DisplayOriginalCaption = TextUtil.ShortenDisplaySentence(text, TextUtil.VERYLONG_THRESHOLD);
            Caption.OverlayOriginalCaption = WithRecentTranscripts(text);
        }

        // Like LiveCaptions mode, the overlay shows `DisplaySentences` previous lines before the current one.
        private static string WithRecentTranscripts(string current)
        {
            List<string> previous;
            lock (recentTranscripts)
                previous = recentTranscripts.Reverse().Take(Setting.DisplaySentences).Reverse().ToList();

            var text = new StringBuilder();
            foreach (var line in previous.Append(current))
            {
                if (text.Length > 0 && Array.IndexOf(TextUtil.PUNC_EOS, text[^1]) == -1)
                    text.Append(TextUtil.isCJChar(text[^1]) ? "。" : ". ");
                else if (text.Length > 0 && !TextUtil.isCJChar(text[^1]))
                    text.Append(' ');
                text.Append(line);
            }
            return text.ToString();
        }

        public static void ShowNotice(string notice)
        {
            Caption.DisplayTranslatedCaption = notice;
            Caption.OverlayCurrentTranslation = notice;
        }

        public static void SyncLoop()
        {
            int idleCount = 0;
            int syncCount = 0;

            while (true)
            {
                if (Window == null || Setting.Transcription.IsExternalStt)
                {
                    Thread.Sleep(Window == null ? 2000 : 100);
                    continue;
                }

                string fullText = string.Empty;
                try
                {
                    // Check LiveCaptions.exe still alive
                    var info = Window.Current;
                    var name = info.Name;
                    // Get the text recognized by LiveCaptions (10-20ms)
                    fullText = LiveCaptionsHandler.GetCaptions(Window);
                }
                catch (ElementNotAvailableException)
                {
                    Window = null;
                    continue;
                }
                if (string.IsNullOrEmpty(fullText))
                    continue;

                // Preprocess
                fullText = RegexPatterns.Acronym().Replace(fullText, "$1$2");
                fullText = RegexPatterns.AcronymWithWords().Replace(fullText, "$1 $2");
                fullText = RegexPatterns.PunctuationSpace().Replace(fullText, "$1 ");
                fullText = RegexPatterns.CJPunctuationSpace().Replace(fullText, "$1");
                // Note: For certain languages (such as Japanese), LiveCaptions excessively uses `\n`.
                // Replace redundant `\n` within sentences with comma or period.
                fullText = TextUtil.ReplaceNewlines(fullText, TextUtil.MEDIUM_THRESHOLD);

                // Prevent adding the last sentence from previous running to log cards
                // before the first sentence is completed.
                if (fullText.IndexOfAny(TextUtil.PUNC_EOS) == -1 && Caption.Contexts.Count > 0)
                    ClearContexts();

                // Get the last sentence.
                int lastEOSIndex;
                if (Array.IndexOf(TextUtil.PUNC_EOS, fullText[^1]) != -1)
                    lastEOSIndex = fullText[0..^1].LastIndexOfAny(TextUtil.PUNC_EOS);
                else
                    lastEOSIndex = fullText.LastIndexOfAny(TextUtil.PUNC_EOS);
                string latestCaption = fullText.Substring(lastEOSIndex + 1);

                // If the last sentence is too short, extend it by adding the previous sentence.
                // Note: LiveCaptions may generate multiple characters including EOS at once.
                if (lastEOSIndex > 0 && Encoding.UTF8.GetByteCount(latestCaption) < TextUtil.SHORT_THRESHOLD)
                {
                    lastEOSIndex = fullText[0..lastEOSIndex].LastIndexOfAny(TextUtil.PUNC_EOS);
                    latestCaption = fullText.Substring(lastEOSIndex + 1);
                }

                // `OverlayOriginalCaption`: The sentence to be displayed on Overlay Window.
                Caption.OverlayOriginalCaption = latestCaption;
                for (int historyCount = Math.Min(Setting.DisplaySentences, Caption.Contexts.Count);
                     historyCount > 0 && lastEOSIndex > 0;
                     historyCount--)
                {
                    lastEOSIndex = fullText[0..lastEOSIndex].LastIndexOfAny(TextUtil.PUNC_EOS);
                    Caption.OverlayOriginalCaption = fullText.Substring(lastEOSIndex + 1);
                }

                // `DisplayOriginalCaption`: The sentence to be displayed on Main Window.
                if (string.CompareOrdinal(Caption.DisplayOriginalCaption, latestCaption) != 0)
                {
                    Caption.DisplayOriginalCaption = latestCaption;
                    // If the last sentence is too long, truncate it when displayed.
                    Caption.DisplayOriginalCaption =
                        TextUtil.ShortenDisplaySentence(Caption.DisplayOriginalCaption, TextUtil.VERYLONG_THRESHOLD);
                }

                // Prepare for `OriginalCaption`. If Expanded, only retain the complete sentence.
                int lastEOS = latestCaption.LastIndexOfAny(TextUtil.PUNC_EOS);
                if (lastEOS != -1)
                    latestCaption = latestCaption.Substring(0, lastEOS + 1);
                // `OriginalCaption`: The sentence to be really translated.
                if (string.CompareOrdinal(Caption.OriginalCaption, latestCaption) != 0)
                {
                    Caption.OriginalCaption = latestCaption;

                    idleCount = 0;
                    if (Caption.OriginalCaption.Length > 0 &&
                        Array.IndexOf(TextUtil.PUNC_EOS, Caption.OriginalCaption[^1]) != -1)
                    {
                        syncCount = 0;
                        pendingTextQueue.Enqueue(new PendingLine(Caption.OriginalCaption));
                    }
                    else if (Encoding.UTF8.GetByteCount(Caption.OriginalCaption) >= TextUtil.SHORT_THRESHOLD)
                        syncCount++;
                }
                else
                    idleCount++;

                // `TranslateFlag` determines whether this sentence should be translated.
                // When `OriginalCaption` remains unchanged, `idleCount` +1; when `OriginalCaption` changes, `MaxSyncInterval` +1.
                if (!string.IsNullOrWhiteSpace(Caption.OriginalCaption) &&
                    (syncCount > Setting.MaxSyncInterval ||
                     idleCount == Setting.MaxIdleInterval))
                {
                    syncCount = 0;
                    pendingTextQueue.Enqueue(new PendingLine(Caption.OriginalCaption));
                }

                Thread.Sleep(25);
            }
        }

        public static async Task TranslateLoop()
        {
            while (true)
            {
                try
                {
                    // Check LiveCaptions.exe still alive
                    if (Window == null && !Setting.Transcription.IsExternalStt && !isSwitchingSource)
                    {
                        Caption.DisplayTranslatedCaption = "[WARNING] LiveCaptions was unexpectedly closed, restarting...";
                        Window = LiveCaptionsHandler.LaunchLiveCaptions();
                        Caption.DisplayTranslatedCaption = "";
                    }

                    // Translate
                    if (pendingTextQueue.TryDequeue(out var pending))
                    {
                        var originalSnapshot = pending.Text;
                        if (string.IsNullOrWhiteSpace(originalSnapshot))
                            continue;

                        if (LogOnlyFlag)
                        {
                            // Sentences from external speech recognition are final, never revisions of the previous one.
                            bool isOverwrite = !Setting.Transcription.IsExternalStt && await IsOverwrite(originalSnapshot);
                            await LogOnly(originalSnapshot, isOverwrite);
                        }
                        else if (pending.KeepOriginal)
                        {
                            // Goes through the queue anyway so that it stays in order with the lines around it.
                            bool isChoke = Array.IndexOf(TextUtil.PUNC_EOS, originalSnapshot[^1]) != -1;
                            translationTaskQueue.Enqueue(token => Task.FromResult((originalSnapshot, isChoke)), originalSnapshot);
                        }
                        else
                        {
                            translationTaskQueue.Enqueue(token => Task.Run(
                                () => Translate(originalSnapshot, token), token), originalSnapshot);
                        }
                    }
                }
                catch (Exception ex)
                {
                    ShowNotice($"[ERROR] Translation loop error: {ex.Message}");
                }

                Thread.Sleep(40);
            }
        }

        public static async Task DisplayLoop()
        {
            while (true)
            {
                var (translatedText, isChoke) = translationTaskQueue.Output;

                if (LogOnlyFlag)
                {
                    Caption.TranslatedCaption = string.Empty;
                    Caption.DisplayTranslatedCaption = "[Paused]";
                    Caption.OverlayNoticePrefix = "[Paused]";
                    Caption.OverlayCurrentTranslation = string.Empty;
                }
                else if (!string.IsNullOrEmpty(RegexPatterns.NoticePrefix().Replace(
                             translatedText, string.Empty).Trim()) &&
                         string.CompareOrdinal(Caption.TranslatedCaption, translatedText) != 0)
                {
                    // Main page
                    Caption.TranslatedCaption = translatedText;
                    Caption.DisplayTranslatedCaption =
                        TextUtil.ShortenDisplaySentence(Caption.TranslatedCaption, TextUtil.VERYLONG_THRESHOLD);

                    // Overlay window
                    if (Caption.TranslatedCaption.Contains("[ERROR]") || Caption.TranslatedCaption.Contains("[WARNING]"))
                        Caption.OverlayCurrentTranslation = Caption.TranslatedCaption;
                    else
                    {
                        var match = RegexPatterns.NoticePrefixAndTranslation().Match(Caption.TranslatedCaption);
                        Caption.OverlayNoticePrefix = match.Groups[1].Value.Trim();
                        Caption.OverlayCurrentTranslation = match.Groups[2].Value.Trim();
                    }
                }

                // In LiveCaptions mode, choke briefly after a complete sentence for visual stability.
                // In external STT modes, each line is already final so display it without artificial lag.
                if (isChoke && !Setting.Transcription.IsExternalStt)
                    Thread.Sleep(720);
                Thread.Sleep(40);
            }
        }

        public static async Task<(string, bool)> Translate(string text, CancellationToken token = default)
        {
            string translatedText;
            bool isChoke = text.Length > 0 && Array.IndexOf(TextUtil.PUNC_EOS, text[^1]) != -1;

            try
            {
                var sw = Setting.MainWindow.LatencyShow ? Stopwatch.StartNew() : null;

                if (Setting.ContextAware && !TranslateAPI.IsLLMBased)
                {
                    translatedText = await TranslateAPI.TranslateFunction($"{Caption.AwareContextsCaption} 🔤 {text} 🔤", token);
                    translatedText = RegexPatterns.TargetSentence().Match(translatedText).Groups[1].Value;
                }
                else
                {
                    translatedText = await TranslateAPI.TranslateFunction(text, token);
                    translatedText = translatedText.Replace("🔤", "");
                }

                if (sw != null)
                {
                    sw.Stop();
                    translatedText = $"[{sw.ElapsedMilliseconds,4} ms] " + translatedText;
                }
            }
            catch (OperationCanceledException ex)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ($"[ERROR] Translation Failed: {ex.Message}", isChoke);
            }

            return (translatedText, isChoke);
        }

        public static async Task Log(string originalText, string translatedText,
            bool isOverwrite = false, CancellationToken token = default)
        {
            string targetLanguage, apiName;
            if (Setting != null)
            {
                targetLanguage = Setting.TargetLanguage;
                apiName = Setting.ApiName;
            }
            else
            {
                targetLanguage = "N/A";
                apiName = "N/A";
            }

            try
            {
                if (isOverwrite)
                    await SQLiteHistoryLogger.DeleteLastTranslation(token);
                await SQLiteHistoryLogger.LogTranslation(originalText, translatedText, targetLanguage, apiName);
                var now = DateTime.Now;
                lastSessionTranslation = new TranslationHistoryEntry
                {
                    Timestamp = now.ToString("yyyy-MM-dd HH:mm"),
                    TimestampFull = now.ToString("yyyy-MM-dd HH:mm:ss"),
                    SourceText = originalText,
                    TranslatedText = translatedText,
                    TargetLanguage = targetLanguage,
                    ApiUsed = apiName
                };
                TranslationLogged?.Invoke();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SnackbarHost.Show("[ERROR] Logging history failed.", ex.Message, SnackbarType.Error,
                    timeout: 2, closeButton: true);
            }
        }

        public static async Task LogOnly(string originalText,
            bool isOverwrite = false, CancellationToken token = default)
        {
            try
            {
                if (isOverwrite)
                    await SQLiteHistoryLogger.DeleteLastTranslation(token);
                await SQLiteHistoryLogger.LogTranslation(originalText, "N/A", "N/A", "LogOnly");
                TranslationLogged?.Invoke();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SnackbarHost.Show("[ERROR] Logging history failed.", ex.Message, SnackbarType.Error,
                    timeout: 2, closeButton: true);
            }
        }

        public static Task AddContexts(CancellationToken token = default)
        {
            var lastLog = lastSessionTranslation;
            if (lastLog == null)
                return Task.CompletedTask;

            if (Caption?.Contexts.Count >= Caption.MAX_CONTEXTS)
                Caption.Contexts.TryDequeue(out _);
            Caption?.Contexts.Enqueue(lastLog);

            Caption?.OnPropertyChanged("DisplayLogCards");
            Caption?.OnPropertyChanged("DisplayPreviousTranslations");
            Caption?.OnPropertyChanged("OverlayPreviousTranslation");
            return Task.CompletedTask;
        }

        public static void ClearContexts()
        {
            lastSessionTranslation = null;
            translationTaskQueue.Clear();
            Caption?.Contexts.Clear();
            lock (recentTranscripts)
                recentTranscripts.Clear();

            Caption?.OnPropertyChanged("DisplayLogCards");
            Caption?.OnPropertyChanged("DisplayPreviousTranslations");
            Caption?.OnPropertyChanged("OverlayPreviousTranslation");
        }

        // If this text is too similar to the last one, overwrite it when logging.
        public static async Task<bool> IsOverwrite(string originalText, CancellationToken token = default)
        {
            string lastOriginalText = await SQLiteHistoryLogger.LoadLastSourceText(token);
            if (lastOriginalText == null)
                return false;

            int minLen = Math.Min(originalText.Length, lastOriginalText.Length);
            originalText = originalText.Substring(0, minLen);
            lastOriginalText = lastOriginalText.Substring(0, minLen);

            double similarity = TextUtil.Similarity(originalText, lastOriginalText);
            return similarity > TextUtil.SIM_THRESHOLD;
        }
    }
}
