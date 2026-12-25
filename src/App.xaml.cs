using System.Windows;

using LiveCaptionsTranslator.apis;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator
{
    public partial class App : Application
    {
        App()
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            Translator.Setting?.Save();

            Task.Run(() => Translator.SyncLoop());
            Task.Run(() => Translator.TranslateLoop());
            Task.Run(() => Translator.DisplayLoop());

            if (Translator.Setting?.Transcription.IsExternalStt == true)
                SpeechTranscriber.Start();
            VrSubtitleOverlay.Start();
        }

        private static void OnProcessExit(object sender, EventArgs e)
        {
            SpeechTranscriber.Stop();
            VrSubtitleOverlay.Stop();
            if (Translator.Window != null)
            {
                LiveCaptionsHandler.RestoreLiveCaptions(Translator.Window);
                LiveCaptionsHandler.KillLiveCaptions(Translator.Window);
            }
        }
    }
}
