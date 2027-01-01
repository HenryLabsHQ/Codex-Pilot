using System.Collections.Generic;

namespace CodexRalphController
{
    public class PresetItem
    {
        public string name { get; set; }
        public string prompt { get; set; }
    }

    // One desktop check, bound to the exact observed turn and queue.
    // Keep it separate from resumeKey, which also authorizes saved prompts.
    public class PauseRequest
    {
        public string key { get; set; }
        public string run { get; set; }
        public string turn { get; set; }
        public string stamp { get; set; }
        public string status { get; set; }
        public long activity { get; set; }
        public string queueKey { get; set; }
        public long until { get; set; }
        public bool automatic { get; set; }
    }

    public class ThreadConfig
    {
        public PauseRequest pauseRequest { get; set; }
        public string group { get; set; }
        public string resumeErrorTurn { get; set; }
        public string resumeInterruptedTurn { get; set; }
        public string resumeQueueKey { get; set; }
        public string resumeRun { get; set; }
        public long resumeUntil { get; set; }
        public string confirmQuotaTurn { get; set; }
        public long confirmQuotaUntil { get; set; }
        public string resumeKey { get; set; }
        public string name { get; set; }
        public bool enabled { get; set; }
        public bool useDefaultPrompt { get; set; }
        public string prompt { get; set; }
        public int maxLoops { get; set; }
        public string stopPhrase { get; set; }
    }

    public class RalphConfig
    {
        public RalphConfig()
        {
            autoComplete = true;
            stallLimit = 3;
            forceIntervalSeconds = 30;
        }
        public bool forceContinue { get; set; }
        public bool forceInterrupted { get; set; }
        public int forceIntervalSeconds { get; set; }
        public bool autoComplete { get; set; }
        public bool recoveryOnly { get; set; }
        public List<string> groups { get; set; }
        public int stallLimit { get; set; }
        public int? cruiseSleepSeconds { get; set; }
        public bool enabled { get; set; }
        public string runId { get; set; }
        public int ownerPid { get; set; }
        public string mode { get; set; }
        public int delaySeconds { get; set; }
        public int minTurnSeconds { get; set; }
        public int maxInlineBlocks { get; set; }
        public string stopPhrase { get; set; }
        public string codexExe { get; set; }
        public string defaultPrompt { get; set; }
        public List<PresetItem> presets { get; set; }
        public Dictionary<string, ThreadConfig> threads { get; set; }
    }

    public class ThreadRow
    {
        public bool nativeQuota { get; set; }
        public bool recoveryOnly { get; set; }
        public bool networkError { get; set; }
        public bool networkRecovery { get; set; }
        public int errorStatus { get; set; }
        public int networkAttempts { get; set; }
        public long? totalTokens { get; set; }
        public long? inputTokens { get; set; }
        public long? cachedInputTokens { get; set; }
        public long? outputTokens { get; set; }
        public long? reasoningOutputTokens { get; set; }
        public long? lastTokens { get; set; }
        public bool quotaLimited { get; set; }
        public bool proxyRecovered { get; set; }
        public long quotaResetAt { get; set; }
        public string quotaReason { get; set; }
        public bool approvalRequired { get; set; }
        public string pauseReason { get; set; }
        public long pauseUntil { get; set; }
        public long pauseAt { get; set; }
        public long lastActivityAt { get; set; }
        public long sleepUntil { get; set; }
        public long lastStopAt { get; set; }
        public int stallCount { get; set; }
        public string resumeKey { get; set; }
        public string id { get; set; }
        public string name { get; set; }
        public string rolloutPath { get; set; }
        public string cwd { get; set; }
        public long updatedAt { get; set; }
        public string updatedStr { get; set; }
        public bool enabled { get; set; }
        public bool queueUnknown { get; set; }
        public bool queued { get; set; }
        public bool queueOwned { get; set; }
        public bool queueUnconfirmed { get; set; }
        public int queueCount { get; set; }
        public long queueSince { get; set; }
        public string queueKey { get; set; }
        public string queueWakeState { get; set; }
        public string pauseCheckKey { get; set; }
        public long pauseCheckAt { get; set; }
        public string lastEventType { get; set; }
        public bool stopPhraseHit { get; set; }
        public string status { get; set; }
        public string lastTurnId { get; set; }
        public string lastEventTime { get; set; }
        public string lastAssistantMessage { get; set; }
        public double sizeMB { get; set; }
        public int loopCount { get; set; }
        public string lastAction { get; set; }
        public int fastStreak { get; set; }
    }

    public class ThreadListResult
    {
        public List<ThreadRow> threads { get; set; }
    }

    public class DaemonPidInfo
    {
        public string runId { get; set; }
        public int parentPid { get; set; }
        public int pid { get; set; }
        public string startedAt { get; set; }
    }
}
