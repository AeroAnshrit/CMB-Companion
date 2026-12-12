using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using CustomDancePlayer;
using LLMUnitySamples;
using UnityEngine;

namespace CMBCompanion
{
    public sealed class AvatarBridge : MonoBehaviour
    {
        [Serializable] private class Request { public string kind; public string target; }
        [Serializable] private class Answer { public bool ok; public string message; }

        private static readonly FieldInfo DanceIndex = typeof(AvatarDanceHandler).GetField("currentIndex", BindingFlags.Instance | BindingFlags.NonPublic);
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
                    case "dance": StartCoroutine(Dance(target, response)); return;
                    case "stop_dance":
                        var dancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
                        if (dancer == null) Reply(response, false, "The dance player is unavailable.");
                        else { dancer.StopPlay(); Reply(response, true, "I stopped dancing."); }
                        return;
                    case "outfits":
                    case "switch_outfit":
                    case "toggle_outfit": Outfits(target, request.kind, response); return;
                    case "status":
                        var statusDancer = FindFirstObjectByType<AvatarDanceHandler>(FindObjectsInactive.Include);
                        var status = "avatar=" + (CurrentAvatar() == null ? "unavailable" : CurrentAvatar().name)
                            + ";dancing=" + (statusDancer != null && statusDancer.IsPlaying)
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

        private static IEnumerator Dance(string title, string response)
        {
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
