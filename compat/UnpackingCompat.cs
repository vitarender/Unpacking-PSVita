// Wwise runtime shim for Unpacking backed by Radical's Ogg Vorbis AudioClip engine.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.UI;

namespace Radical
{
    public static class Runtime
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern string Target();
    }

    public static class Vita
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool OpenKeyboard(string title, string initialText, int maxLen);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int PollKeyboard(out string result);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int RawDpadY();

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int RawButtons();

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern int PollCheatAction();

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern bool GetCheatFlag(int id);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void SetCheatFlag(int id, bool value);
    }

    public static class Audio
    {
        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern AudioClip CreateOggClip(string packPath, long offset, int size, int channels, int rate, int samples, bool stream);

        [MethodImpl(MethodImplOptions.InternalCall)]
        public static extern void ReleaseFsb5Clip(AudioClip clip);
    }
}

namespace UnpackingWwise
{
    public static class Runtime
    {
        // Keep RuntimeAnimatorController rooted for Rewired TouchInteractable icall signatures.
        public static RuntimeAnimatorController _preserveRuntimeAnimatorController;

        struct WemEntry
        {
            public long Offset;
            public int Size;
            public byte Channels;
            public byte IsStream;
            public int Rate;
            public int Samples;
        }

        struct ActionEntry
        {
            public byte Scope;
            public byte Type;
            public uint Target;
        }

        class Node
        {
            public byte Kind;
            public float VolDb;
            public float PitchCents;
            public byte Loop;
            public byte Mode;
            public uint SrcId;
            public byte IsStream;
            public uint[] Children;
            public byte GroupType;
            public uint GroupId;
            public uint DefaultSwitch;
            public Dictionary<uint, uint[]> SwitchCases;
            public uint[] SwitchAssoc;
            public uint[] ArgGroups;
            public byte[] ArgTypes;
            public uint[] TreeKeys;
            public uint[] TreeVals;
            public int SeqIndex;
            public int LastRand = -1;
        }

        class Voice
        {
            public uint PlayingId;
            public uint EventId;
            public uint RootNodeId;
            public uint ActiveTargetId;
            public ulong GameObjId;
            public bool IsMusic;
            public bool IsLoop;
            public float BaseVol;
            public AudioSource Source;
            public uint WemId;
            public AudioClip OwnedStreamClip;
        }

        static bool s_inited;
        static bool s_available;
        static string s_packPath = "wwise/audio.oggpack";
        static readonly Dictionary<uint, WemEntry> s_wems = new Dictionary<uint, WemEntry>();
        static readonly Dictionary<uint, ActionEntry[]> s_events = new Dictionary<uint, ActionEntry[]>();
        static readonly Dictionary<uint, Node> s_nodes = new Dictionary<uint, Node>();

        static readonly Dictionary<uint, uint> s_states = new Dictionary<uint, uint>();
        static readonly Dictionary<ulong, Dictionary<uint, uint>> s_switches = new Dictionary<ulong, Dictionary<uint, uint>>();
        static readonly Dictionary<uint, uint> s_globalSwitches = new Dictionary<uint, uint>();
        static readonly Dictionary<uint, float> s_rtpcs = new Dictionary<uint, float>();

        static GameObject s_host;
        static readonly List<Voice> s_voices = new List<Voice>();
        static readonly List<AudioSource> s_sfxPool = new List<AudioSource>();
        static int s_sfxCursor;
        static uint s_nextPlayingId = 1;
        static readonly System.Random s_rng = new System.Random(1337);

        // Bounded LRU cache for non-streaming SFX clips (keeps Vita RAM small).
        const int MaxSfxClips = 48;
        static readonly Dictionary<uint, AudioClip> s_sfxClips = new Dictionary<uint, AudioClip>();
        static readonly LinkedList<uint> s_sfxLru = new LinkedList<uint>();
        static readonly Dictionary<uint, LinkedListNode<uint>> s_sfxLruNodes = new Dictionary<uint, LinkedListNode<uint>>();

        static readonly uint RtpcMaster = Hash("volume_master");
        static readonly uint RtpcMusic = Hash("volume_music");
        static readonly uint RtpcSfx = Hash("volume_sfx");

        static float s_masterVol = 1f;
        static float s_musicVol = 1f;
        static float s_sfxVol = 1f;

        public static uint Hash(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            uint h = 2166136261u;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                h = (h * 16777619u) ^ (byte)(c & 0xFF);
            }
            return h;
        }

        public static bool IsInitialized()
        {
            EnsureLoaded();
            return true;
        }

        public static ulong GetGameObjId(GameObject go)
        {
            return go != null ? (ulong)(uint)go.GetInstanceID() : 0UL;
        }

        static void EnsureHost()
        {
            if (s_host != null) return;
            s_host = new GameObject("_UnpackingWwise");
            UnityEngine.Object.DontDestroyOnLoad(s_host);
            for (int i = 0; i < 16; i++)
            {
                AudioSource src = s_host.AddComponent<AudioSource>();
                src.playOnAwake = false;
                src.spatialBlend = 0f;
                s_sfxPool.Add(src);
            }
        }

        static void EnsureLoaded()
        {
            if (s_inited) return;
            s_inited = true;
            try
            {
                string graphPath = Path.Combine(Application.dataPath, "wwise/wwise_graph.bin");
                if (!File.Exists(graphPath))
                    graphPath = Path.Combine(Application.streamingAssetsPath, "wwise/wwise_graph.bin");
                if (!File.Exists(graphPath))
                {
                    Debug.LogWarning("UnpackingWwise: wwise_graph.bin not found at " + graphPath);
                    return;
                }
                LoadGraph(graphPath);
                s_available = s_wems.Count > 0;
                Debug.Log("UnpackingWwise: loaded " + s_events.Count + " events, " + s_nodes.Count + " nodes, " + s_wems.Count + " Ogg streams");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("UnpackingWwise init failed: " + ex.Message);
            }
        }

        static void LoadGraph(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (BinaryReader br = new BinaryReader(fs))
            {
                uint magic = br.ReadUInt32();
                uint ver = br.ReadUInt32();
                if (magic != 0x53575755u || ver != 1u) return; // "UWWS"
                uint wemCount = br.ReadUInt32();
                uint eventCount = br.ReadUInt32();
                uint nodeCount = br.ReadUInt32();

                for (uint i = 0; i < wemCount; i++)
                {
                    uint wid = br.ReadUInt32();
                    WemEntry e;
                    e.Offset = br.ReadInt64();
                    e.Size = br.ReadInt32();
                    e.Channels = br.ReadByte();
                    e.IsStream = br.ReadByte();
                    e.Rate = br.ReadInt32();
                    e.Samples = br.ReadInt32();
                    s_wems[wid] = e;
                }

                for (uint i = 0; i < eventCount; i++)
                {
                    uint eid = br.ReadUInt32();
                    int acnt = br.ReadUInt16();
                    ActionEntry[] acts = new ActionEntry[acnt];
                    for (int j = 0; j < acnt; j++)
                    {
                        acts[j].Scope = br.ReadByte();
                        acts[j].Type = br.ReadByte();
                        acts[j].Target = br.ReadUInt32();
                    }
                    s_events[eid] = acts;
                }

                for (uint i = 0; i < nodeCount; i++)
                {
                    uint nid = br.ReadUInt32();
                    byte kind = br.ReadByte();
                    Node nd = new Node { Kind = kind };
                    if (kind == 2)
                    {
                        nd.SrcId = br.ReadUInt32();
                        nd.VolDb = br.ReadSingle();
                        nd.PitchCents = br.ReadSingle();
                        nd.Loop = br.ReadByte();
                        nd.IsStream = br.ReadByte();
                    }
                    else if (kind == 5)
                    {
                        nd.VolDb = br.ReadSingle();
                        nd.PitchCents = br.ReadSingle();
                        nd.Loop = br.ReadByte();
                        nd.Mode = br.ReadByte();
                        int n = br.ReadUInt16();
                        nd.Children = new uint[n];
                        for (int j = 0; j < n; j++) nd.Children[j] = br.ReadUInt32();
                    }
                    else if (kind == 6)
                    {
                        nd.VolDb = br.ReadSingle();
                        nd.GroupType = br.ReadByte();
                        nd.GroupId = br.ReadUInt32();
                        nd.DefaultSwitch = br.ReadUInt32();
                        int cc = br.ReadUInt16();
                        nd.SwitchCases = new Dictionary<uint, uint[]>(cc);
                        for (int j = 0; j < cc; j++)
                        {
                            uint sw = br.ReadUInt32();
                            int cn = br.ReadUInt16();
                            uint[] ch = new uint[cn];
                            for (int k = 0; k < cn; k++) ch[k] = br.ReadUInt32();
                            nd.SwitchCases[sw] = ch;
                        }
                    }
                    else if (kind == 7)
                    {
                        nd.VolDb = br.ReadSingle();
                        int n = br.ReadUInt16();
                        nd.Children = new uint[n];
                        for (int j = 0; j < n; j++) nd.Children[j] = br.ReadUInt32();
                    }
                    else if (kind == 10)
                    {
                        nd.VolDb = br.ReadSingle();
                        br.ReadSingle(); // durMs
                        int n = br.ReadUInt16();
                        nd.Children = new uint[n];
                        for (int j = 0; j < n; j++) nd.Children[j] = br.ReadUInt32();
                    }
                    else if (kind == 11)
                    {
                        nd.VolDb = br.ReadSingle();
                        nd.Mode = br.ReadByte();
                        int sn = br.ReadUInt16();
                        nd.Children = new uint[sn];
                        for (int j = 0; j < sn; j++) nd.Children[j] = br.ReadUInt32();
                        nd.GroupType = br.ReadByte();
                        nd.GroupId = br.ReadUInt32();
                        nd.DefaultSwitch = br.ReadUInt32();
                        int an = br.ReadUInt16();
                        nd.SwitchAssoc = new uint[an];
                        for (int j = 0; j < an; j++) nd.SwitchAssoc[j] = br.ReadUInt32();
                    }
                    else if (kind == 12)
                    {
                        nd.VolDb = br.ReadSingle();
                        int argc = br.ReadByte();
                        int treec = br.ReadUInt16();
                        nd.ArgGroups = new uint[argc];
                        nd.ArgTypes = new byte[argc];
                        for (int j = 0; j < argc; j++)
                        {
                            nd.ArgGroups[j] = br.ReadUInt32();
                            nd.ArgTypes[j] = br.ReadByte();
                        }
                        nd.TreeKeys = new uint[treec];
                        nd.TreeVals = new uint[treec];
                        for (int j = 0; j < treec; j++)
                        {
                            nd.TreeKeys[j] = br.ReadUInt32();
                            nd.TreeVals[j] = br.ReadUInt32();
                        }
                    }
                    else if (kind == 13)
                    {
                        nd.VolDb = br.ReadSingle();
                        nd.Loop = br.ReadByte();
                        int n = br.ReadUInt16();
                        nd.Children = new uint[n];
                        for (int j = 0; j < n; j++) nd.Children[j] = br.ReadUInt32();
                    }
                    s_nodes[nid] = nd;
                }
            }
        }

        static float DbToLinear(float db)
        {
            if (db <= -96f) return 0f;
            float v = Mathf.Pow(10f, db / 20f);
            return v > 1.5f ? 1.5f : v;
        }

        static float CentsToPitch(float cents)
        {
            if (Mathf.Abs(cents) < 1f) return 1f;
            return Mathf.Clamp(Mathf.Pow(2f, cents / 1200f), 0.25f, 4f);
        }

        static uint LookupStateOrSwitch(byte groupType, uint groupId, ulong goId)
        {
            uint val;
            if (groupType == 1)
            {
                if (s_states.TryGetValue(groupId, out val)) return val;
                return 0;
            }
            Dictionary<uint, uint> map;
            if (goId != 0 && s_switches.TryGetValue(goId, out map) && map.TryGetValue(groupId, out val))
                return val;
            if (s_globalSwitches.TryGetValue(groupId, out val)) return val;
            if (s_states.TryGetValue(groupId, out val)) return val;
            return 0;
        }

        static uint EvalDecisionTree(Node ms, ulong goId)
        {
            if (ms.TreeKeys == null || ms.TreeKeys.Length == 0) return 0;
            int depth = ms.ArgGroups != null ? ms.ArgGroups.Length : 0;
            return EvalTreeLevel(ms, 0, 0, depth, goId);
        }

        static uint EvalTreeLevel(Node ms, int nodeIdx, int level, int depth, ulong goId)
        {
            if (nodeIdx < 0 || nodeIdx >= ms.TreeVals.Length) return 0;
            uint val = ms.TreeVals[nodeIdx];
            if (level >= depth) return val;
            int childStart = (int)(val & 0xFFFFu);
            int childCount = (int)((val >> 16) & 0xFFFFu);
            if (childCount <= 0 || childStart + childCount > ms.TreeKeys.Length) return 0;

            uint want = LookupStateOrSwitch(ms.ArgTypes[level], ms.ArgGroups[level], goId);
            int fallbackIdx = -1;
            for (int i = 0; i < childCount; i++)
            {
                int ci = childStart + i;
                uint k = ms.TreeKeys[ci];
                if (k == want && want != 0)
                {
                    uint r = EvalTreeLevel(ms, ci, level + 1, depth, goId);
                    if (r != 0) return r;
                }
                if (k == 0) fallbackIdx = ci;
            }
            if (fallbackIdx >= 0) return EvalTreeLevel(ms, fallbackIdx, level + 1, depth, goId);
            return 0;
        }

        static AudioClip GetOrCreateSfxClip(uint wemId)
        {
            AudioClip clip;
            if (s_sfxClips.TryGetValue(wemId, out clip))
            {
                LinkedListNode<uint> ln;
                if (s_sfxLruNodes.TryGetValue(wemId, out ln))
                {
                    s_sfxLru.Remove(ln);
                    s_sfxLru.AddFirst(ln);
                }
                return clip;
            }
            WemEntry w;
            if (!s_wems.TryGetValue(wemId, out w)) return null;
            clip = Radical.Audio.CreateOggClip(s_packPath, w.Offset, w.Size, w.Channels, w.Rate, w.Samples, false);
            if (clip == null) return null;

            while (s_sfxClips.Count >= MaxSfxClips && s_sfxLru.Last != null)
            {
                uint evict = s_sfxLru.Last.Value;
                s_sfxLru.RemoveLast();
                s_sfxLruNodes.Remove(evict);
                AudioClip old;
                if (s_sfxClips.TryGetValue(evict, out old))
                {
                    s_sfxClips.Remove(evict);
                    if (old != null) Radical.Audio.ReleaseFsb5Clip(old);
                }
            }
            s_sfxClips[wemId] = clip;
            s_sfxLruNodes[wemId] = s_sfxLru.AddFirst(wemId);
            return clip;
        }

        static AudioClip CreateStreamClip(uint wemId)
        {
            WemEntry w;
            if (!s_wems.TryGetValue(wemId, out w)) return null;
            return Radical.Audio.CreateOggClip(s_packPath, w.Offset, w.Size, w.Channels, w.Rate, w.Samples, true);
        }

        static AudioSource PickSfxSource()
        {
            EnsureHost();
            for (int i = 0; i < s_sfxPool.Count; i++)
            {
                int idx = (s_sfxCursor + i) % s_sfxPool.Count;
                if (!s_sfxPool[idx].isPlaying)
                {
                    s_sfxCursor = (idx + 1) % s_sfxPool.Count;
                    return s_sfxPool[idx];
                }
            }
            AudioSource s = s_sfxPool[s_sfxCursor];
            s_sfxCursor = (s_sfxCursor + 1) % s_sfxPool.Count;
            return s;
        }

        static void ResolveMusicWem(uint nodeId, ulong goId, ref float volDb, out uint wemId, int depth)
        {
            wemId = 0;
            Node nd;
            if (depth > 16 || !s_nodes.TryGetValue(nodeId, out nd)) return;
            volDb += nd.VolDb;
            if (nd.Kind == 12)
            {
                uint nxt = EvalDecisionTree(nd, goId);
                if (nxt != 0) ResolveMusicWem(nxt, goId, ref volDb, out wemId, depth + 1);
            }
            else if (nd.Kind == 13)
            {
                if (nd.Children != null && nd.Children.Length > 0)
                {
                    uint seg = nd.Children[nd.SeqIndex % nd.Children.Length];
                    ResolveMusicWem(seg, goId, ref volDb, out wemId, depth + 1);
                }
            }
            else if (nd.Kind == 10)
            {
                if (nd.Children != null)
                {
                    for (int i = 0; i < nd.Children.Length; i++)
                    {
                        float dv = volDb;
                        uint w;
                        ResolveMusicWem(nd.Children[i], goId, ref dv, out w, depth + 1);
                        if (w != 0) { volDb = dv; wemId = w; return; }
                    }
                }
            }
            else if (nd.Kind == 11)
            {
                if (nd.Children == null || nd.Children.Length == 0) return;
                if (nd.Mode == 3 && nd.SwitchAssoc != null && nd.SwitchAssoc.Length > 0)
                {
                    uint sw = LookupStateOrSwitch(nd.GroupType, nd.GroupId, goId);
                    if (sw == 0) sw = nd.DefaultSwitch;
                    for (int i = 0; i < nd.SwitchAssoc.Length && i < nd.Children.Length; i++)
                    {
                        if (nd.SwitchAssoc[i] == sw && nd.Children[i] != 0) { wemId = nd.Children[i]; return; }
                    }
                }
                wemId = nd.Children[0];
            }
        }

        static void PlayNode(uint eventId, uint nodeId, uint rootNodeId, ulong goId, uint playingId, float volDb, float pitchCents, bool loop, int depth)
        {
            Node nd;
            if (depth > 16 || !s_nodes.TryGetValue(nodeId, out nd)) return;
            volDb += nd.VolDb;
            pitchCents += nd.PitchCents;
            if (nd.Loop != 0) loop = true;

            if (nd.Kind == 2) // Sound
            {
                if (nd.SrcId == 0 || !s_wems.ContainsKey(nd.SrcId)) return;
                bool isStream = nd.IsStream != 0 || loop || s_wems[nd.SrcId].IsStream != 0;
                float baseVol = DbToLinear(volDb);
                float pitch = CentsToPitch(pitchCents);

                if (loop || isStream)
                {
                    EnsureHost();
                    AudioSource src = s_host.AddComponent<AudioSource>();
                    src.playOnAwake = false;
                    src.spatialBlend = 0f;
                    src.loop = loop;
                    src.pitch = pitch;
                    src.volume = baseVol * s_sfxVol * s_masterVol;
                    AudioClip clip = CreateStreamClip(nd.SrcId);
                    if (clip == null) { UnityEngine.Object.Destroy(src); return; }
                    src.clip = clip;
                    src.Play();
                    s_voices.Add(new Voice
                    {
                        PlayingId = playingId, EventId = eventId, RootNodeId = rootNodeId,
                        ActiveTargetId = nodeId, GameObjId = goId, IsMusic = false, IsLoop = loop,
                        BaseVol = baseVol, Source = src, WemId = nd.SrcId, OwnedStreamClip = clip
                    });
                }
                else
                {
                    AudioClip clip = GetOrCreateSfxClip(nd.SrcId);
                    if (clip == null) return;
                    AudioSource src = PickSfxSource();
                    src.Stop();
                    src.loop = false;
                    src.pitch = pitch;
                    src.volume = baseVol * s_sfxVol * s_masterVol;
                    src.clip = clip;
                    src.Play();
                }
            }
            else if (nd.Kind == 5) // RanSeq
            {
                if (nd.Children == null || nd.Children.Length == 0) return;
                int idx;
                if (nd.Mode == 1 || nd.Children.Length == 1)
                {
                    idx = nd.SeqIndex % nd.Children.Length;
                    nd.SeqIndex = (nd.SeqIndex + 1) % nd.Children.Length;
                }
                else
                {
                    idx = s_rng.Next(nd.Children.Length);
                    if (idx == nd.LastRand && nd.Children.Length > 1) idx = (idx + 1) % nd.Children.Length;
                    nd.LastRand = idx;
                }
                PlayNode(eventId, nd.Children[idx], rootNodeId, goId, playingId, volDb, pitchCents, loop, depth + 1);
            }
            else if (nd.Kind == 6) // Switch
            {
                if (nd.SwitchCases == null) return;
                uint sw = LookupStateOrSwitch(nd.GroupType, nd.GroupId, goId);
                uint[] list;
                if (!nd.SwitchCases.TryGetValue(sw, out list))
                    nd.SwitchCases.TryGetValue(nd.DefaultSwitch, out list);
                if (list != null)
                {
                    for (int i = 0; i < list.Length; i++)
                        PlayNode(eventId, list[i], rootNodeId, goId, playingId, volDb, pitchCents, loop, depth + 1);
                }
            }
            else if (nd.Kind == 7) // ActorMixer
            {
                if (nd.Children == null) return;
                for (int i = 0; i < nd.Children.Length; i++)
                    PlayNode(eventId, nd.Children[i], rootNodeId, goId, playingId, volDb, pitchCents, loop, depth + 1);
            }
            else if (nd.Kind == 12 || nd.Kind == 13 || nd.Kind == 10 || nd.Kind == 11) // Music
            {
                StartOrUpdateMusicVoice(eventId, nodeId, goId, playingId);
            }
        }

        static void StartOrUpdateMusicVoice(uint eventId, uint rootNodeId, ulong goId, uint playingId)
        {
            // Stop any existing music voice for the same rootNodeId.
            for (int i = s_voices.Count - 1; i >= 0; i--)
            {
                if (s_voices[i].IsMusic && s_voices[i].RootNodeId == rootNodeId)
                {
                    DisposeVoice(s_voices[i]);
                    s_voices.RemoveAt(i);
                }
            }
            float volDb = 0f;
            uint wemId;
            ResolveMusicWem(rootNodeId, goId, ref volDb, out wemId, 0);
            EnsureHost();
            AudioSource src = s_host.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.spatialBlend = 0f;
            src.loop = true;
            float baseVol = DbToLinear(volDb);
            src.volume = baseVol * s_musicVol * s_masterVol;
            AudioClip clip = wemId != 0 ? CreateStreamClip(wemId) : null;
            if (clip != null)
            {
                src.clip = clip;
                src.Play();
                Debug.Log("UnpackingWwise: music start wem=" + wemId + " vol=" + src.volume);
            }
            s_voices.Add(new Voice
            {
                PlayingId = playingId, EventId = eventId, RootNodeId = rootNodeId,
                ActiveTargetId = wemId, GameObjId = goId, IsMusic = true, IsLoop = true,
                BaseVol = baseVol, Source = src, WemId = wemId, OwnedStreamClip = clip
            });
        }

        static void RefreshMusicVoices()
        {
            for (int i = 0; i < s_voices.Count; i++)
            {
                Voice v = s_voices[i];
                if (!v.IsMusic) continue;
                float volDb = 0f;
                uint wemId;
                ResolveMusicWem(v.RootNodeId, v.GameObjId, ref volDb, out wemId, 0);
                if (wemId == v.WemId) continue;
                if (v.Source != null) v.Source.Stop();
                if (v.OwnedStreamClip != null)
                {
                    Radical.Audio.ReleaseFsb5Clip(v.OwnedStreamClip);
                    v.OwnedStreamClip = null;
                }
                v.WemId = wemId;
                v.BaseVol = DbToLinear(volDb);
                if (wemId != 0 && v.Source != null)
                {
                    AudioClip clip = CreateStreamClip(wemId);
                    v.OwnedStreamClip = clip;
                    v.Source.clip = clip;
                    v.Source.volume = v.BaseVol * s_musicVol * s_masterVol;
                    if (clip != null)
                    {
                        v.Source.Play();
                        Debug.Log("UnpackingWwise: music switch wem=" + wemId + " vol=" + v.Source.volume);
                    }
                }
            }
        }

        static void DisposeVoice(Voice v)
        {
            if (v.Source != null)
            {
                v.Source.Stop();
                v.Source.clip = null;
                UnityEngine.Object.Destroy(v.Source);
                v.Source = null;
            }
            if (v.OwnedStreamClip != null)
            {
                Radical.Audio.ReleaseFsb5Clip(v.OwnedStreamClip);
                v.OwnedStreamClip = null;
            }
        }

        static void UpdateVolumes()
        {
            for (int i = 0; i < s_voices.Count; i++)
            {
                Voice v = s_voices[i];
                if (v.Source != null)
                    v.Source.volume = v.BaseVol * (v.IsMusic ? s_musicVol : s_sfxVol) * s_masterVol;
            }
        }

        static void CleanupFinishedVoices()
        {
            for (int i = s_voices.Count - 1; i >= 0; i--)
            {
                Voice v = s_voices[i];
                if (!v.IsMusic && !v.IsLoop && (v.Source == null || !v.Source.isPlaying))
                {
                    DisposeVoice(v);
                    s_voices.RemoveAt(i);
                }
            }
        }

        public static uint PostEventByName(string name, GameObject go)
        {
            return PostEventById(Hash(name), go);
        }

        public static uint PostEventById(uint eventId, GameObject go)
        {
            EnsureLoaded();
            if (!s_available || eventId == 0) return 0;
            CleanupFinishedVoices();
            ActionEntry[] acts;
            if (!s_events.TryGetValue(eventId, out acts)) return 0;
            ulong goId = GetGameObjId(go);
            uint pid = s_nextPlayingId++;

            for (int i = 0; i < acts.Length; i++)
            {
                ActionEntry a = acts[i];
                if (a.Type == 4) // Play
                {
                    PlayNode(eventId, a.Target, a.Target, goId, pid, 0f, 0f, false, 0);
                }
                else if (a.Type == 1) // Stop
                {
                    StopTarget(a.Target, a.Scope == 2 || a.Scope == 1 ? 0UL : goId);
                }
                else if (a.Type == 2) // Pause
                {
                    PauseTarget(a.Target, true);
                }
                else if (a.Type == 3) // Resume
                {
                    PauseTarget(a.Target, false);
                }
            }
            return pid;
        }

        static void StopTarget(uint targetId, ulong goId)
        {
            for (int i = s_voices.Count - 1; i >= 0; i--)
            {
                Voice v = s_voices[i];
                bool match = (targetId == 0 || v.RootNodeId == targetId || v.ActiveTargetId == targetId)
                          && (goId == 0 || v.GameObjId == goId);
                if (match)
                {
                    DisposeVoice(v);
                    s_voices.RemoveAt(i);
                }
            }
        }

        static void PauseTarget(uint targetId, bool pause)
        {
            for (int i = 0; i < s_voices.Count; i++)
            {
                Voice v = s_voices[i];
                if (v.Source == null) continue;
                if (targetId == 0 || v.RootNodeId == targetId || v.IsMusic)
                {
                    if (pause) v.Source.Pause();
                    else v.Source.UnPause();
                }
            }
        }

        public static void StopPlayingID(uint playingId)
        {
            for (int i = s_voices.Count - 1; i >= 0; i--)
            {
                if (s_voices[i].PlayingId == playingId)
                {
                    DisposeVoice(s_voices[i]);
                    s_voices.RemoveAt(i);
                }
            }
        }

        public static void StopAll(ulong goId)
        {
            StopTarget(0, goId);
        }

        public static int ExecuteActionOnEvent(uint eventId, int actionType, GameObject go)
        {
            if (actionType == 0) // Stop
            {
                ActionEntry[] acts;
                if (s_events.TryGetValue(eventId, out acts))
                {
                    ulong goId = GetGameObjId(go);
                    for (int i = 0; i < acts.Length; i++) StopTarget(acts[i].Target, goId);
                }
            }
            else if (actionType == 1) PauseTarget(0, true);
            else if (actionType == 2) PauseTarget(0, false);
            return 1; // AK_Success
        }

        public static int SetStateByName(string group, string state)
        {
            return SetStateById(Hash(group), Hash(state));
        }

        public static int SetStateById(uint groupId, uint stateId)
        {
            EnsureLoaded();
            uint prev;
            if (s_states.TryGetValue(groupId, out prev) && prev == stateId) return 1;
            s_states[groupId] = stateId;
            RefreshMusicVoices();
            return 1;
        }

        public static int GetStateByName(string group, out uint stateId)
        {
            EnsureLoaded();
            if (!s_states.TryGetValue(Hash(group), out stateId)) stateId = 0;
            return 1;
        }

        public static int SetSwitchByName(string group, string sw, GameObject go)
        {
            return SetSwitchById(Hash(group), Hash(sw), go);
        }

        public static int SetSwitchById(uint groupId, uint switchId, GameObject go)
        {
            EnsureLoaded();
            s_globalSwitches[groupId] = switchId;
            ulong goId = GetGameObjId(go);
            if (goId != 0)
            {
                Dictionary<uint, uint> map;
                if (!s_switches.TryGetValue(goId, out map))
                {
                    map = new Dictionary<uint, uint>();
                    s_switches[goId] = map;
                }
                map[groupId] = switchId;
            }
            return 1;
        }

        public static int SetRTPCByName(string name, float val)
        {
            return SetRTPCById(Hash(name), val);
        }

        public static int SetRTPCById(uint rtpcId, float val)
        {
            EnsureLoaded();
            s_rtpcs[rtpcId] = val;
            float norm = val > 1.01f ? Mathf.Clamp01(val / 100f) : Mathf.Clamp01(val);
            if (rtpcId == RtpcMaster) { s_masterVol = norm; UpdateVolumes(); }
            else if (rtpcId == RtpcMusic) { s_musicVol = norm; UpdateVolumes(); }
            else if (rtpcId == RtpcSfx) { s_sfxVol = norm; UpdateVolumes(); }
            return 1;
        }

        public static int GetRTPCById(uint rtpcId, out float val)
        {
            EnsureLoaded();
            if (!s_rtpcs.TryGetValue(rtpcId, out val)) val = 1f;
            return 1;
        }

        public static int Suspend()
        {
            PauseTarget(0, true);
            return 1;
        }

        public static int Wakeup()
        {
            PauseTarget(0, false);
            return 1;
        }
    }
}

namespace UnpackingVita
{
    public static class Keyboard
    {
        static bool s_active;

        public static bool OpenFromSteam(int mode, int lineMode, string description, uint maxChars, string existingText)
        {
            if (Radical.Runtime.Target() != "vita") return false;
            string init = existingText ?? "";
            if (init == "Album") init = "";
            int limit = maxChars > 0 && maxChars <= 64 ? (int)maxChars : 16;
            bool ok = Radical.Vita.OpenKeyboard(string.IsNullOrEmpty(description) ? "Album Name" : description, init, limit);
            if (ok) s_active = true;
            return ok;
        }

        public static int Poll(out string text)
        {
            text = null;
            if (!s_active) return 0;
            int rc = Radical.Vita.PollKeyboard(out string entered);
            if (rc == 0) return 0;
            s_active = false;
            if (rc == 1)
            {
                entered = entered != null ? entered.Trim() : "";
                if (string.IsNullOrWhiteSpace(entered)) entered = "Sadie";
                text = entered;
                return 1;
            }
            return -1;
        }
    }

    public static class GameplayZoom
    {
        static int s_lastZoomFrame = -1;
        static int s_prevDpadDir;

        public static void NotifyZoom()
        {
            s_lastZoomFrame = Time.frameCount;
        }

        public static int PollFallbackZoom(int screen, int screenSwitch, int zoomLevel, int zoomMin, int zoomMax, bool playbackActive)
        {
            int dir;
            if (Radical.Runtime.Target() == "vita")
            {
                dir = Radical.Vita.RawDpadY();
            }
            else
            {
                float dy = Input.GetAxisRaw("Joy1Axis8");
                dir = dy > 0.5f ? 1 : (dy < -0.5f ? -1 : 0);
            }
            bool edge = dir != 0 && dir != s_prevDpadDir;
            s_prevDpadDir = dir;
            // gameUIScript.ScreenIndex.Gameplay == 0
            if (!edge || screen != 0 || screenSwitch != 0 || playbackActive) return 0;
            if (Time.frameCount == s_lastZoomFrame) return 0;
            if (dir > 0 && zoomLevel < zoomMax) return 1;
            if (dir < 0 && zoomLevel > zoomMin) return -1;
            return 0;
        }
    }

    public static class Cheats
    {
        static bool s_syncedGame;
        static bool s_lastOverlayPlace;

        public static int PollAction()
        {
            if (Radical.Runtime.Target() != "vita") return 0;
            return Radical.Vita.PollCheatAction();
        }

        // Returns 1 to enable m_itemsValidAnywhere, -1 to disable, 0 for no change.
        public static int SyncPlaceAnywhere(bool currentGameValue)
        {
            if (Radical.Runtime.Target() != "vita") return 0;
            bool ov = Radical.Vita.GetCheatFlag(0);
            if (!s_syncedGame)
            {
                s_syncedGame = true;
                if (currentGameValue != ov)
                {
                    Radical.Vita.SetCheatFlag(0, currentGameValue);
                    s_lastOverlayPlace = currentGameValue;
                    return 0;
                }
                s_lastOverlayPlace = ov;
                return 0;
            }
            if (ov != s_lastOverlayPlace)
            {
                s_lastOverlayPlace = ov;
                if (ov != currentGameValue) return ov ? 1 : -1;
            }
            else if (currentGameValue != ov)
            {
                Radical.Vita.SetCheatFlag(0, currentGameValue);
                s_lastOverlayPlace = currentGameValue;
            }
            return 0;
        }

        public static int[] AllStickerIds()
        {
            int[] ids = new int[25];
            for (int i = 0; i < 25; i++) ids[i] = i + 1;
            return ids;
        }
    }

    public static class GamepadBridge
    {
        // Injects live PS Vita hardware buttons into controlScheme_gamepad.m_curGamepadButtonState.
        public static void ApplyVitaButtons(bool[] curState)
        {
            if (curState == null || curState.Length < 22) return;
            if (Radical.Runtime.Target() != "vita") return;
            int b = Radical.Vita.RawButtons();
            // Do not leak L+R+SELECT (VitaRender menu combo) into game controls.
            if ((b & 0x0301) == 0x0301) return;
            if ((b & 0x4000) != 0) curState[3]  = true; // Cross     -> ActionBottomRow1
            if ((b & 0x2000) != 0) curState[4]  = true; // Circle    -> ActionBottomRow2
            if ((b & 0x8000) != 0) curState[6]  = true; // Square    -> ActionTopRow1
            if ((b & 0x1000) != 0) curState[7]  = true; // Triangle  -> ActionTopRow2
            if ((b & 0x0100) != 0) curState[9]  = true; // LTrigger  -> LeftShoulder1 (Prev Room/Page)
            if ((b & 0x0200) != 0) curState[11] = true; // RTrigger  -> RightShoulder1 (Next Room/Page)
            if ((b & 0x0001) != 0) curState[13] = true; // Select    -> Center1 (Photo Mode)
            if ((b & 0x0008) != 0) curState[14] = true; // Start     -> Center2 (Pause Menu)
            if ((b & 0x0010) != 0) curState[18] = true; // DPadUp
            if ((b & 0x0020) != 0) curState[19] = true; // DPadRight
            if ((b & 0x0040) != 0) curState[20] = true; // DPadDown
            if ((b & 0x0080) != 0) curState[21] = true; // DPadLeft
        }
    }

    public static class LocalSave
    {
        static string[] s_cachedFiles = new string[0];

        static string SaveDir()
        {
            string root = Application.persistentDataPath ?? "";
            string trimmed = root.TrimEnd('/', '\\');
            string dir = trimmed.EndsWith("/saves", StringComparison.OrdinalIgnoreCase) ||
                         trimmed.EndsWith("\\saves", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : Path.Combine(root, "saves");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

        static string SavePath(string name)
        {
            string clean = string.IsNullOrEmpty(name) ? "save.sav" : Path.GetFileName(name);
            return Path.Combine(SaveDir(), clean);
        }

        public static bool FileWrite(string pchFile, byte[] pvData, int cubData)
        {
            try
            {
                if (string.IsNullOrEmpty(pchFile) || pvData == null || cubData < 0) return false;
                if (cubData > pvData.Length) cubData = pvData.Length;
                string dst = SavePath(pchFile);
                string tmp = dst + ".tmp";
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(pvData, 0, cubData);
                    fs.Flush();
                }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning("LocalSave.FileWrite failed: " + ex.Message);
                return false;
            }
        }

        public static int FileRead(string pchFile, byte[] pvData, int cubDataToRead)
        {
            try
            {
                if (string.IsNullOrEmpty(pchFile) || pvData == null || cubDataToRead <= 0) return 0;
                string path = SavePath(pchFile);
                if (!File.Exists(path)) return 0;
                using (FileStream fs = File.OpenRead(path))
                {
                    int want = Math.Min(cubDataToRead, pvData.Length);
                    int total = 0;
                    while (total < want)
                    {
                        int r = fs.Read(pvData, total, want - total);
                        if (r <= 0) break;
                        total += r;
                    }
                    return total;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("LocalSave.FileRead failed: " + ex.Message);
                return 0;
            }
        }

        public static bool FileExists(string pchFile)
        {
            try { return !string.IsNullOrEmpty(pchFile) && File.Exists(SavePath(pchFile)); }
            catch { return false; }
        }

        public static int GetFileSize(string pchFile)
        {
            try
            {
                if (string.IsNullOrEmpty(pchFile)) return 0;
                string path = SavePath(pchFile);
                if (!File.Exists(path)) return 0;
                return (int)new FileInfo(path).Length;
            }
            catch { return 0; }
        }

        public static bool FileDelete(string pchFile)
        {
            try
            {
                if (string.IsNullOrEmpty(pchFile)) return false;
                string path = SavePath(pchFile);
                if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch { return false; }
        }

        public static int GetFileCount()
        {
            try
            {
                string dir = SaveDir();
                string[] all = Directory.GetFiles(dir, "*.sav");
                Array.Sort(all, StringComparer.OrdinalIgnoreCase);
                s_cachedFiles = all;
                return all.Length;
            }
            catch
            {
                s_cachedFiles = new string[0];
                return 0;
            }
        }

        public static string GetFileNameAndSize(int iFile, out int pnFileSizeInBytes)
        {
            pnFileSizeInBytes = 0;
            try
            {
                if (s_cachedFiles == null || iFile < 0 || iFile >= s_cachedFiles.Length) return "";
                string p = s_cachedFiles[iFile];
                if (File.Exists(p)) pnFileSizeInBytes = (int)new FileInfo(p).Length;
                return Path.GetFileName(p);
            }
            catch { return ""; }
        }
    }

    public static class UiHelper
    {
        struct AlbumImgEntry
        {
            public byte[] Src;
            public int Len;
            public int Sig;
            public int W;
            public int H;
            public TextureFormat Fmt;
            public byte[] Raw;
        }

        static readonly AlbumImgEntry[] s_imgCache = new AlbumImgEntry[8];
        static int s_imgCacheNext;
        static readonly Texture2D[] s_texLastKey = new Texture2D[4];
        static readonly byte[][] s_texLastSrc = new byte[4][];
        static readonly int[] s_texLastLen = new int[4];
        static readonly int[] s_texLastSig = new int[4];

        static int QuickSig(byte[] b)
        {
            if (b == null || b.Length == 0) return 0;
            int n = b.Length;
            int h = n * 31;
            h = h * 31 + b[0];
            h = h * 31 + b[n >> 2];
            h = h * 31 + b[n >> 1];
            h = h * 31 + b[(n * 3) >> 2];
            h = h * 31 + b[n - 1];
            return h;
        }

        public static void ClearAlbumImageCache()
        {
            for (int i = 0; i < s_imgCache.Length; i++) s_imgCache[i] = default(AlbumImgEntry);
            s_imgCacheNext = 0;
            for (int i = 0; i < s_texLastKey.Length; i++)
            {
                s_texLastKey[i] = null;
                s_texLastSrc[i] = null;
                s_texLastLen[i] = 0;
                s_texLastSig[i] = 0;
            }
        }

        // Deduplicates redundant per-frame LoadImage calls during album page flips and caches decoded pixels.
        public static bool LoadAlbumImageCached(Texture2D tex, byte[] data)
        {
            if (tex == null || data == null || data.Length == 0)
                return ImageConversion.LoadImage(tex, data);

            int len = data.Length;
            int sig = QuickSig(data);

            int texSlot = -1;
            for (int i = 0; i < s_texLastKey.Length; i++)
            {
                if (s_texLastKey[i] == tex)
                {
                    if (s_texLastSrc[i] == data && s_texLastLen[i] == len && s_texLastSig[i] == sig)
                        return true;
                    texSlot = i;
                    break;
                }
                if (texSlot < 0 && s_texLastKey[i] == null) texSlot = i;
            }
            if (texSlot < 0) texSlot = 0;

            for (int i = 0; i < s_imgCache.Length; i++)
            {
                AlbumImgEntry e = s_imgCache[i];
                if (e.Src == data && e.Len == len && e.Sig == sig && e.Raw != null)
                {
                    if (tex.format == e.Fmt && ((tex.width == e.W && tex.height == e.H) || tex.Resize(e.W, e.H)))
                    {
                        tex.LoadRawTextureData(e.Raw);
                        tex.Apply(false, false);
                        s_texLastKey[texSlot] = tex;
                        s_texLastSrc[texSlot] = data;
                        s_texLastLen[texSlot] = len;
                        s_texLastSig[texSlot] = sig;
                        return true;
                    }
                    break;
                }
            }

            bool ok = ImageConversion.LoadImage(tex, data);
            if (ok)
            {
                s_texLastKey[texSlot] = tex;
                s_texLastSrc[texSlot] = data;
                s_texLastLen[texSlot] = len;
                s_texLastSig[texSlot] = sig;
                byte[] raw = tex.GetRawTextureData();
                if (raw != null && raw.Length > 0)
                {
                    s_imgCache[s_imgCacheNext] = new AlbumImgEntry
                    {
                        Src = data,
                        Len = len,
                        Sig = sig,
                        W = tex.width,
                        H = tex.height,
                        Fmt = tex.format,
                        Raw = raw
                    };
                    s_imgCacheNext = (s_imgCacheNext + 1) % s_imgCache.Length;
                }
            }
            return ok;
        }

        public static void DisablePixelPerfectCanvases()
        {
            if (Radical.Runtime.Target() != "vita") return;
            Canvas[] canvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
            if (canvases == null) return;
            for (int i = 0; i < canvases.Length; i++)
            {
                if (canvases[i] != null && canvases[i].pixelPerfect)
                    canvases[i].pixelPerfect = false;
            }
        }

        public static void HideAndRewire(Component comp)
        {
            if (comp == null || comp.gameObject == null) return;
            Selectable[] sels = comp.GetComponentsInChildren<Selectable>(true);
            for (int i = 0; i < sels.Length; i++)
            {
                Selectable s = sels[i];
                if (s == null) continue;
                s.interactable = false;
                Navigation nav = s.navigation;
                if (nav.selectOnUp != null && nav.selectOnUp.navigation.selectOnDown == s)
                {
                    Navigation upNav = nav.selectOnUp.navigation;
                    upNav.selectOnDown = nav.selectOnDown;
                    nav.selectOnUp.navigation = upNav;
                }
                if (nav.selectOnDown != null && nav.selectOnDown.navigation.selectOnUp == s)
                {
                    Navigation downNav = nav.selectOnDown.navigation;
                    downNav.selectOnUp = nav.selectOnUp;
                    nav.selectOnDown.navigation = downNav;
                }
            }
            comp.gameObject.SetActive(false);
        }
    }
}
