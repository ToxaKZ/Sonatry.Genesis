using System.Collections.Generic;
using UnityEngine;

namespace Genesis.Speech
{
    [RequireComponent(typeof(AudioSource))]
    public sealed class UnitRadio : MonoBehaviour
    {
        private const int QueueLimit = 4;
        private readonly Dictionary<string, AudioClip> clips = new Dictionary<string, AudioClip>();
        private readonly Dictionary<string, AudioClip> battleClips = new Dictionary<string, AudioClip>();
        private readonly Dictionary<string, double> lastCue = new Dictionary<string, double>();
        private readonly List<Cue> queue = new List<Cue>(QueueLimit);
        private AudioSource source, battleSource;
        private Cue current;
        private bool captureActive;
        private bool muted;

        public bool Muted
        {
            get => muted;
            set
            {
                muted = value;
                if (muted)
                {
                    source?.Stop();
                    queue.Clear();
                }
            }
        }

        private void Awake()
        {
            source = GetComponent<AudioSource>();
            source.playOnAwake = false;
            source.spatialBlend = 0;
            source.volume = 0.8f;
            gameObject.AddComponent<AudioHighPassFilter>().cutoffFrequency = 290f;
            gameObject.AddComponent<AudioLowPassFilter>().cutoffFrequency = 3400f;

            var battleAudio = new GameObject("Звуки башен");
            battleAudio.transform.SetParent(transform, false);
            battleSource = battleAudio.AddComponent<AudioSource>();
            battleSource.playOnAwake = false;
            battleSource.spatialBlend = 0;
            battleSource.volume = 0.55f;

            clips.Add("CommandAccepted", Resources.Load<AudioClip>("GenesisRadio/accepted"));
            clips.Add("TargetsFrozen", Resources.Load<AudioClip>("GenesisRadio/freeze"));
            clips.Add("ShotFired", Resources.Load<AudioClip>("GenesisRadio/shot"));
            clips.Add("ColdImmuneTargetDetected", Resources.Load<AudioClip>("GenesisRadio/immune"));
            clips.Add("SupportDestroyed", Resources.Load<AudioClip>("GenesisRadio/support"));
            battleClips.Add("ShotFired", Resources.Load<AudioClip>("GenesisBattle/thunder"));
            battleClips.Add("CryoPulseExecuted", Resources.Load<AudioClip>("GenesisBattle/frost"));
            battleClips.Add("GroupPulled", Resources.Load<AudioClip>("GenesisBattle/vortex"));
            battleClips.Add("BurstStarted", Resources.Load<AudioClip>("GenesisBattle/spark"));
        }

        public void Play(string eventKind, bool priority = false)
        {
            if (muted || !clips.TryGetValue(eventKind, out var clip) || clip == null)
                return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (eventKind != "CommandAccepted")
            {
                if (lastCue.TryGetValue(eventKind, out double last) && now - last < 1.25)
                    return;
                lastCue[eventKind] = now;
            }
            priority |= eventKind == "SupportDestroyed";
            if (queue.Count == QueueLimit)
            {
                if (!priority)
                    return;
                queue.RemoveAt(queue.Count - 1);
            }
            var item = new Cue(clip, now, priority);
            if (priority)
            {
                if (!current.Priority)
                    source.Stop();
                queue.Insert(0, item);
            }
            else
            {
                queue.Add(item);
            }
        }

        public void PlayBattle(string eventKind)
        {
            if (!captureActive && battleClips.TryGetValue(eventKind, out var clip) && clip != null)
                battleSource.PlayOneShot(clip);
        }

        public void StopPlayback()
        {
            source?.Stop();
            battleSource?.Stop();
            queue.Clear();
            lastCue.Clear();
        }

        public void SetCaptureActive(bool active)
        {
            if (active == captureActive)
                return;
            captureActive = active;
            battleSource.mute = active;
            if (active)
                battleSource.Stop();
            if (!active || source == null || !source.isPlaying)
                return;
            source.Stop();
            if (current.Priority && queue.Count < QueueLimit)
                queue.Insert(0, current);
        }

        private void Update()
        {
            if (muted || captureActive || source.isPlaying)
                return;
            double now = Time.realtimeSinceStartupAsDouble;
            while (queue.Count > 0)
            {
                current = queue[0];
                queue.RemoveAt(0);
                if (!current.Priority && now - current.QueuedAt > 4)
                    continue;
                source.clip = current.Clip;
                source.Play();
                break;
            }
        }

        private readonly struct Cue
        {
            internal AudioClip Clip { get; }
            internal double QueuedAt { get; }
            internal bool Priority { get; }

            internal Cue(AudioClip clip, double queuedAt, bool priority)
            {
                Clip = clip;
                QueuedAt = queuedAt;
                Priority = priority;
            }
        }
    }
}
