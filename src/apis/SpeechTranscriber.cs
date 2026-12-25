using LiveCaptionsTranslator.models;

namespace LiveCaptionsTranslator.apis
{
    /*
     * Unified control surface for external PC-audio STT providers (OpenAI Realtime and Deepgram).
     */
    public static class SpeechTranscriber
    {
        public static event Action? StatusChanged;

        static SpeechTranscriber()
        {
            OpenAITranscriber.StatusChanged += () => StatusChanged?.Invoke();
            DeepgramTranscriber.StatusChanged += () => StatusChanged?.Invoke();
        }

        public static bool IsRunning => Translator.Setting?.Transcription.Source switch
        {
            TranscriptionSetting.SOURCE_OPENAI => OpenAITranscriber.IsRunning,
            TranscriptionSetting.SOURCE_DEEPGRAM => DeepgramTranscriber.IsRunning,
            _ => OpenAITranscriber.IsRunning || DeepgramTranscriber.IsRunning
        };

        public static string Status => Translator.Setting?.Transcription.Source switch
        {
            TranscriptionSetting.SOURCE_OPENAI => OpenAITranscriber.Status,
            TranscriptionSetting.SOURCE_DEEPGRAM => DeepgramTranscriber.Status,
            _ => "Stopped"
        };

        public static void Start()
        {
            switch (Translator.Setting?.Transcription.Source)
            {
                case TranscriptionSetting.SOURCE_OPENAI:
                    DeepgramTranscriber.Stop();
                    OpenAITranscriber.Start();
                    break;
                case TranscriptionSetting.SOURCE_DEEPGRAM:
                    OpenAITranscriber.Stop();
                    DeepgramTranscriber.Start();
                    break;
            }
        }

        public static void Stop()
        {
            OpenAITranscriber.Stop();
            DeepgramTranscriber.Stop();
        }

        public static void Restart()
        {
            if (!IsRunning)
                return;
            Stop();
            Start();
        }
    }
}
