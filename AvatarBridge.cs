using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using CustomDancePlayer;
using LLMUnitySamples;
using UnityEngine;

namespace CMBCompanion
{
    [DefaultExecutionOrder(10000)]
    public sealed class AvatarBridge : MonoBehaviour
    {
        [Serializable] private class Request { public string kind; public string target; }
        [Serializable] private class Answer { public bool ok; public string message; }

        private static readonly FieldInfo DanceIndex = typeof(AvatarDanceHandler).GetField("currentIndex", BindingFlags.Instance | BindingFlags.NonPublic);
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo DanceAudio = typeof(AvatarDanceHandler).GetField("audioSource", PrivateInstance);
        private static readonly FieldInfo DanceAnimator = typeof(AvatarDanceHandler).GetField("animator", PrivateInstance);
        private static readonly FieldInfo DanceRoutine = typeof(AvatarDanceHandler).GetField("playRoutine", PrivateInstance);
        private static readonly FieldInfo DanceStartTime = typeof(AvatarDanceHandler).GetField("playStartTime", PrivateInstance);
        private static readonly FieldInfo DanceScheduled = typeof(AvatarDanceHandler).GetField("scheduledCo", PrivateInstance);
        private static readonly FieldInfo DanceGuard = typeof(AvatarDanceHandler).GetField("guardActive", PrivateInstance);
        private static readonly FieldInfo DanceHold = typeof(AvatarDanceHandler).GetField("holdDuringTransition", PrivateInstance);
        private static readonly MethodInfo DanceCleanup = typeof(AvatarDanceHandler).GetMethod("StopAndUnload", PrivateInstance);
        private static readonly MethodInfo DanceUnfreeze = typeof(AvatarDanceHandler).GetMethod("UnfreezeAnimator", PrivateInstance);
        private static readonly int Talking = Animator.StringToHash("isTalking");
        private readonly Dictionary<string, float> thinking = new Dictionary<string, float>();
        private string directory;
        private float nextPoll;
        private float speakingUntil;
        private bool controlledTalk;
        private Animator animator;
        private Transform head;
        private Quaternion baseline;
        private Quaternion lastPose;
        private bool posed;
        private AvatarDanceHandler pausedDancer;
        private Animator pausedAnimator;
        private float pausedSpeed;
        private float pausedPosition;
        private string pausedTrack;
        private int danceIntent;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        public static void Initialize()
        {
            var bridge = new GameObject("CMB Companion Avatar Bridge").AddComponent<AvatarBridge>();
            DontDestroyOnLoad(bridge.gameObject);
        }

        private void Awake()
        {
            directory = Path.Combine(Application.persistentDataPath, "CMBCompanion");
            Directory.CreateDirectory(directory);
            Debug.Log("[CMB Companion] Avatar controls are ready.");
        }

        private void Update()
        {
            if (pausedDancer != null && pausedAnimator != null && pausedDancer.IsPlaying)
            {
                pausedAnimator.speed = 0;
                var pausedAudio = DanceAudio?.GetValue(pausedDancer) as AudioSource;
                if (pausedAudio != null && pausedAudio.clip != null)
                {
                    if (pausedAudio.isPlaying) pausedAudio.Pause();
                }
                else DanceStartTime?.SetValue(pausedDancer, Time.time - pausedPosition);
            }
            if (Time.unscaledTime < nextPoll) return;
            nextPoll = Time.unscaledTime + 0.1f;
            foreach (var chat in FindObjectsByType<ChatBot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (chat.streamAudioSource != null && chat.streamAudioSource.clip != null) chat.streamAudioSource.clip = null;

            var model = CurrentAvatar();
            var currentAnimator = model == null ? null : model.GetComponentsInChildren<Animator>().FirstOrDefault(a => a.isHuman && a.isActiveAndEnabled);
            if (currentAnimator != animator)
            {
                ClearPose();
                animator = currentAnimator;
                head = animator == null ? null : animator.GetBoneTransform(HumanBodyBones.Head);
            }
            if (pausedDancer != null && (!pausedDancer.IsPlaying || pausedDancer.GetCurrentStableId() != pausedTrack
                || pausedAnimator == null))
                ClearPause(false);

            foreach (var request in Directory.GetFiles(directory, "*.request", SearchOption.TopDirectoryOnly).OrderBy(path => path).Take(20))
                RunRequest(request);
            foreach (var key in thinking.Where(entry => entry.Value < Time.unscaledTime).Select(entry => entry.Key).ToArray())
                thinking.Remove(key);
        }

        private void LateUpdate()
        {
            bool speaking = Time.unscaledTime < speakingUntil;
            bool waiting = thinking.Count > 0 && !speaking;
            if (animator != null && (waiting || speaking || controlledTalk))
                animator.SetBool(Talking, speaking);
            controlledTalk = speaking || waiting;
            if (!waiting || head == null)
            {
                ClearPose();
                return;
            }
            if (!posed || !SameRotation(head.localRotation, lastPose)) baseline = head.localRotation;
            var time = Time.unscaledTime;
            lastPose = baseline * Quaternion.Euler(-5f + 2f * Mathf.Sin(time * 2f), 4f * Mathf.Sin(time * 1.3f), 9f);
            head.localRotation = lastPose;
            posed = true;
        }

        private void ClearPose()
        {
            if (posed && head != null && SameRotation(head.localRotation, lastPose))
                head.localRotation = baseline;
            posed = false;
        }

        private static bool SameRotation(Quaternion a, Quaternion b)
        {
            return Mathf.Abs(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w) > 0.999999f;
        }

        private static GameObject CurrentAvatar()
        {
            var loader = FindFirstObjectByType<VRMLoader>();
            var model = loader == null ? null : loader.GetCurrentModel();
            if (model != null) return model;
            var controller = FindFirstObjectByType<AvatarAnimatorController>();
            return controller == null || controller.animator == null ? null : controller.animator.gameObject;
        }

        private void RunRequest(string filename)
        {
            string response = Path.ChangeExtension(filename, ".response");
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(filename) > TimeSpan.FromSeconds(15))
                {
                    File.Delete(filename);
                    return;
                }
                var request = JsonUtility.FromJson<Request>(File.ReadAllText(filename));
                File.Delete(filename);
                string target = (request.target ?? "").Trim();
                switch (request.kind)
                {
                    case "think_begin": thinking[target] = Time.unscaledTime + 50; return;
                    case "think_end": thinking.Remove(target); return;
                    case "speak_begin": speakingUntil = Time.unscaledTime + 40f; return;
                    case "speak_end": speakingUntil = 0; return;
                    case "dance": StartCoroutine(Dance(target, response, ++danceIntent)); return;
                    case "stop_dance": ++danceIntent; StopDance(response); return;
                    case "pause_dance": PauseDance(response); return;
                    case "resume_dance": ResumeDance(response); return;
                    case "sit_on_window": SitOnWindow(target, response); return;
                    case "stand_up":
                        var seat = FindFirstObjectByType<AvatarWindowHandler>();
                        if (seat == null) Reply(response, false, "Window sitting is unavailable.");
                        else { seat.ForceExitWindowSitting(); Reply(response, true, "I stood up."); }
                        return;
                    case "outfits":
                    case "switch_outfit":
                    case "toggle_outfit": Outfits(target, request.kind, response); return;
                    case "status":
                        var statusDancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
                        var status = "avatar=" + (CurrentAvatar() == null ? "unavailable" : CurrentAvatar().name)
                            + ";dancing=" + (statusDancer != null && statusDancer.IsPlaying && pausedDancer == null)
                            + ";paused=" + (pausedDancer != null) + ";position="
                            + (pausedDancer != null ? pausedPosition : statusDancer == null ? 0f : statusDancer.GetPlaybackTime())
                                .ToString("F3", System.Globalization.CultureInfo.InvariantCulture)
                            + ";thinking=" + (thinking.Count > 0) + ";speaking=" + (Time.unscaledTime < speakingUntil)
                            + ";head=" + (head != null) + ";posed=" + posed + ";buzzMuted="
                            + FindObjectsByType<ChatBot>(FindObjectsInactive.Include, FindObjectsSortMode.None).All(chat =>
                                chat.streamAudioSource == null || chat.streamAudioSource.clip == null);
                        Reply(response, true, status);
                        return;
                    default: Reply(response, false, "That avatar action is unavailable."); return;
                }
            }
            catch (Exception error)
            {
                Debug.LogWarning("[CMB Companion] Avatar request failed: " + error.Message);
                Reply(response, false, "Mate Engine couldn't complete that avatar action.");
            }
        }

        private IEnumerator Dance(string title, string response, int intent)
        {
            ClearPause(false);
            var dancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
            if (dancer == null || !dancer.gameObject.activeInHierarchy)
            {
                Reply(response, false, "The dance player is unavailable.");
                yield break;
            }
            int index = title.Length == 0 ? 0 : dancer.FindIndexByTitle(title);
            if (index < 0 || !dancer.PlayIndex(index))
            {
                Reply(response, false, title.Length == 0 ? "I couldn't start a dance from my library." : "I couldn't start the dance called " + title + ".");
                yield break;
            }
            float deadline = Time.unscaledTime + 5f;
            while (Time.unscaledTime < deadline)
            {
                if (intent != danceIntent)
                {
                    Reply(response, false, "That dance was interrupted.");
                    yield break;
                }
                if (dancer.IsPlaying && dancer.GetCurrentClip() != null && dancer.GetPlaybackLength() > 0
                    && DanceIndex != null && (int)DanceIndex.GetValue(dancer) == index)
                {
                    Reply(response, true, title.Length == 0 ? "I'm dancing." : "I'm dancing to " + title + ".");
                    yield break;
                }
                yield return null;
            }
            Reply(response, false, "Mate Engine couldn't start that dance.");
        }

        private void StopDance(string response)
        {
            ClearPause(false);
            var dancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
            if (dancer == null || !dancer.gameObject.activeInHierarchy)
            {
                Reply(response, false, "The dance player is unavailable.");
                return;
            }
            CancelDanceRoutine(dancer, DanceRoutine);
            CancelDanceRoutine(dancer, DanceScheduled);
            DanceGuard?.SetValue(dancer, false);
            DanceHold?.SetValue(dancer, false);
            var audio = DanceAudio?.GetValue(dancer) as AudioSource;
            if (audio != null) audio.Stop();
            DanceCleanup.Invoke(dancer, null);
            DanceUnfreeze?.Invoke(dancer, null);
            bool stopped = !dancer.IsPlaying && (audio == null || audio.clip == null);
            Reply(response, stopped, stopped ? "I stopped dancing." : "The dance player hasn't stopped yet.");
        }

        private static void CancelDanceRoutine(AvatarDanceHandler dancer, FieldInfo field)
        {
            var coroutine = field?.GetValue(dancer) as Coroutine;
            if (coroutine != null)
            {
                dancer.StopCoroutine(coroutine);
                field.SetValue(dancer, null);
            }
        }

        private void PauseDance(string response)
        {
            if (pausedDancer != null)
            {
                Reply(response, true, "The dance is paused.");
                return;
            }
            var dancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
            if (dancer == null || !dancer.IsPlaying)
            {
                Reply(response, false, "There is no active dance to pause. Say ‘stop’ to cancel a dance that's starting.");
                return;
            }
            var audio = DanceAudio?.GetValue(dancer) as AudioSource;
            var danceAnimator = DanceAnimator?.GetValue(dancer) as Animator ?? animator;
            if (danceAnimator == null)
            {
                Reply(response, false, "This dance isn't ready to pause. You can still stop it.");
                return;
            }
            pausedDancer = dancer;
            pausedAnimator = danceAnimator;
            pausedTrack = dancer.GetCurrentStableId();
            pausedSpeed = danceAnimator.speed > 0 ? danceAnimator.speed : 1;
            pausedPosition = dancer.GetPlaybackTime();
            danceAnimator.speed = 0;
            if (audio != null) audio.Pause();
            Reply(response, true, "I paused the dance.");
        }

        private void ResumeDance(string response)
        {
            if (pausedDancer == null)
            {
                Reply(response, false, "There is no paused dance to resume.");
                return;
            }
            ClearPause(true);
            Reply(response, true, "I resumed the dance.");
        }

        private void ClearPause(bool resume)
        {
            if (pausedAnimator != null && pausedAnimator.speed == 0f) pausedAnimator.speed = pausedSpeed;
            if (resume && pausedDancer != null)
            {
                var audio = DanceAudio?.GetValue(pausedDancer) as AudioSource;
                if (audio != null && audio.clip != null)
                {
                    audio.Play();
                    audio.time = pausedPosition;
                }
                DanceStartTime?.SetValue(pausedDancer, Time.time - pausedPosition);
            }
            pausedDancer = null;
            pausedAnimator = null;
            pausedTrack = null;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr handle, StringBuilder title, int capacity);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr handle, StringBuilder name, int capacity);

        private void SitOnWindow(string target, string response)
        {
            var seat = FindFirstObjectByType<AvatarWindowHandler>();
            if (seat == null || animator == null || SaveLoadHandler.Instance == null ||
                (bool)SeatCall(seat, "IsSitBlocked"))
            {
                Reply(response, false, "I can't sit right now. Stop any current animation and try again.");
                return;
            }
            bool folder = target.Length == 0 || string.Equals(target, "folder", StringComparison.OrdinalIgnoreCase);
            SeatCall(seat, "UpdateCachedWindows");
            var matches = new List<Tuple<IntPtr, string, AvatarWindowHandler.RECT>>();
            var windows = (IEnumerable)SeatField("cachedWindows").GetValue(seat);
            foreach (var window in windows)
            {
                var type = window.GetType();
                var handle = (IntPtr)type.GetField("hwnd").GetValue(window);
                if ((bool)SeatCall(seat, "IsWindowMaximized", handle) || (bool)SeatCall(seat, "IsWindowFullscreen", window)) continue;
                var title = new StringBuilder(300);
                if (GetWindowText(handle, title, title.Capacity) == 0) continue;
                var app = new StringBuilder(100);
                GetClassName(handle, app, app.Capacity);
                string name = title.ToString();
                if ((folder && app.ToString() == "CabinetWClass") || (!folder && name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0))
                    matches.Add(Tuple.Create(handle, name, (AvatarWindowHandler.RECT)type.GetField("rect").GetValue(window)));
            }
            var exact = matches.Where(match => string.Equals(match.Item2, target, StringComparison.OrdinalIgnoreCase)).ToArray();
            var selected = exact.Length == 1 ? exact[0] : matches.Count == 1 ? matches[0] : null;
            if (selected == null)
            {
                Reply(response, false, matches.Count > 1 ? "Which open window? Give me its full title."
                    : "Open the folder in a restored File Explorer window, then tell me its title.");
                return;
            }

            seat.ForceExitWindowSitting();
            SaveLoadHandler.Instance.data.enableWindowSitting = true;
            SeatField("lastDesktopPosition").SetValue(seat, SeatCall(seat, "GetUnityWindowPosition"));
            SeatField("snappedHWND").SetValue(seat, selected.Item1);
            SeatField("snapFraction").SetValue(seat, 0.5f);
            animator.SetBool("isWindowSit", true);
            animator.SetBool("isTaskbarSit", false);
            animator.Update(0f);
            SeatCall(seat, "CalibrateSeatAnchorToDesktopY", selected.Item3.Top + seat.seatOffsetPx);
            SeatField("_postSettleFrames").SetValue(seat, 1);
            SeatField("_postSettleRecalib").SetValue(seat, true);
            SeatCall(seat, "SetTopMost", true);
            SeatCall(seat, "PinToTarget", selected.Item3);
            Reply(response, true, "I'm sitting on the " + selected.Item2 + " window.");
        }

        private static FieldInfo SeatField(string name) => typeof(AvatarWindowHandler).GetField(name, PrivateInstance);
        private static object SeatCall(AvatarWindowHandler seat, string method, params object[] args) =>
            typeof(AvatarWindowHandler).GetMethod(method, PrivateInstance).Invoke(seat, args);

        private static void Outfits(string target, string operation, string response)
        {
            var model = CurrentAvatar();
            var clothes = model == null ? null : model.GetComponentsInChildren<MEClothes>(true).FirstOrDefault(c => !c.isScriptLoader);
            var available = clothes == null ? Array.Empty<MEClothes.OutfitEntry>() : clothes.entries.Where(e =>
                e != null && !string.IsNullOrWhiteSpace(e.name) && e.gameObjects != null && e.gameObjects.Any(o => o != null)).ToArray();
            if (available.Length == 0)
            {
                Reply(response, operation == "outfits", "This avatar has no switchable outfits or accessories.");
                return;
            }
            var choices = string.Join(", ", available.Select(e => e.name + (IsWearing(e) ? " (on)" : " (off)")));
            if (operation == "outfits" || target.Length == 0)
            {
                Reply(response, true, "My available outfit and accessory options are: " + choices + ".");
                return;
            }
            var matches = available.Where(e => string.Equals(e.name, target, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
            {
                Reply(response, false, "Choose an exact name: " + choices + ".");
                return;
            }
            var selected = matches[0];
            bool wasOn = IsWearing(selected);
            bool shouldBeOn = operation != "toggle_outfit" || !wasOn;
            if (wasOn != shouldBeOn)
                clothes.ActivateOutfit(Array.IndexOf(clothes.entries, selected));
            bool active = IsWearing(selected);
            if (active != shouldBeOn) Reply(response, false, "I couldn't change " + selected.name + ".");
            else Reply(response, true, active ? "I'm now wearing " + selected.name + "." : "I took off " + selected.name + ".");
        }

        private static bool IsWearing(MEClothes.OutfitEntry entry)
        {
            return entry.gameObjects.Any(item => item != null && item.activeSelf);
        }

        private static void Reply(string path, bool ok, string message)
        {
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonUtility.ToJson(new Answer { ok = ok, message = message }));
            File.Move(temporary, path);
            Debug.Log("[CMB Companion] " + message);
        }
    }
}
