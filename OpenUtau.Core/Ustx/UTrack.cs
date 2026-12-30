using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Api;
using OpenUtau.Core.Render;
using OpenUtau.Core.Vst;
using OpenUtau.Classic;
using Serilog;
using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public class URenderSettings {
        public string? renderer;
        public string? resampler;
        public string? wavtool;

        [YamlIgnore] public IRenderer Renderer { get; set; }
        [YamlIgnore] public IResampler Resampler { get; set; }
        [YamlIgnore] public IWavtool Wavtool { get; set; }

        public void Validate(UTrack track) {
            if (track.Singer == null || !track.Singer.Found) {
                renderer = null;
                resampler = null;
                wavtool = null;
            }
            if (track.Singer == null || Render.SineRenderer.IsFallbackActive(track)) {
                Renderer = Render.SineRenderer.RendererFor(track);
                Resampler = null;
                Wavtool = null;
                return;
            }
            if (track.Singer.SingerType == USingerType.UTVocal) renderer = Renderers.UTVOCAL;
            else if (renderer == Renderers.UTVOCAL) renderer = null;
            if (string.IsNullOrEmpty(renderer)) {
                renderer = Renderers.GetDefaultRenderer(track.Singer.SingerType);
            }
            if (track.Singer is UTVocal.UTVSinger bank &&
                (Renderer is not UTVocal.UTVRenderer current || current.Capabilities != bank.Capabilities)) {
                Renderer = new UTVocal.UTVRenderer(bank.Capabilities);
            } else if (renderer != Renderer?.ToString()) {
                Renderer = Renderers.CreateRenderer(renderer);
            }
            if (renderer == Renderers.CLASSIC) {
                if (string.IsNullOrEmpty(resampler)) {
                    if (!Util.Preferences.Default.DefaultResamplers.TryGetValue(renderer, out resampler)) {
                        resampler = null;
                    }
                }
                if (string.IsNullOrEmpty(resampler) || resampler != Resampler?.ToString()) {
                    Resampler = ToolsManager.Inst.GetResampler(resampler);
                    resampler = Resampler.ToString();
                }
                if (string.IsNullOrEmpty(wavtool)) {
                    if (!Util.Preferences.Default.DefaultWavtools.TryGetValue(renderer, out wavtool)) {
                        wavtool = null;
                    }
                }
                if (string.IsNullOrEmpty(wavtool) || wavtool != Wavtool?.ToString()) {
                    Wavtool = ToolsManager.Inst.GetWavtool(wavtool);
                    wavtool = Wavtool.ToString();
                }
            } else {
                wavtool = null;
                Wavtool = null;
            }
        }

        public URenderSettings Clone() {
            return new URenderSettings {
                renderer = renderer,
                resampler = resampler,
                wavtool = wavtool,
            };
        }
    }

    public class UTrack : IUnknownYamlHolder {
        /// <summary>W27：文件里我们没建模的键（原样保留，保存时写回）。见 <see cref="UstxYaml"/>。</summary>
        [YamlIgnore]
        public UnknownYaml? Unknown { get; set; }

        private UTrackSound? sound;
        [YamlMember(Alias = "utv_sound", ApplyNamingConventions = false)]
        public UTrackSound? Sound {
            get => sound;
            set => sound = value?.Checked();
        }
        [YamlIgnore] public bool IsInstrument => Sound?.Role == TrackSoundRole.Instrument;
        [YamlIgnore] public bool UsesSinger => Sound == null || Sound.Role == TrackSoundRole.Singer;

        public string? singer;
        public string? phonemizer;
        public URenderSettings RendererSettings { get; set; } = new URenderSettings();

        private USinger? singer_;

        [YamlIgnore]
        public USinger? Singer {
            get => singer_;
            set {
                if (singer_ != value) {
                    singer_ = value;
                    VoiceColorExp = null;
                }
            }
        }
        [YamlIgnore] public Phonemizer Phonemizer { get; set; } = PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
        [YamlIgnore] public string PhonemizerTag => Phonemizer.Tag;
        [YamlIgnore] public int TrackNo { set; get; }
        public string TrackName { get; set; } = "New Track";
        public string TrackColor { get; set; } = "Blue";
        [YamlIgnore] public bool Muted { set; get; }
        public bool Mute { get; set; }
        public bool Solo { get; set; }
        // Per-track post-processing FX.  null = no FX configured (bypass).
        // Backwards compatible: older ustx files simply load with this null.
        public UMixFx MixFx { get; set; }
        /// <summary>Per-track VST plugin slots saved with the UTV desktop state.</summary>
        public List<VstPluginSlot> VstSlots { get; set; } = new();
        private volatile List<UTrackEffect>? effectRack;
        /// <summary>Null preserves the legacy EQ/COMP/REV/VST signal path. Edits publish a new list.</summary>
        public List<UTrackEffect>? EffectRack {
            get => effectRack;
            set { effectRack = value; SignalChain.TrackRackSource.Refresh(this); }
        }
        public double Volume { set; get; }
        public double Pan { set; get; }
        [YamlIgnore] public TrackRouting Routing { get; internal set; } = TrackRouting.Direct;
        private volatile UTrackAutomation automation = UTrackAutomation.Empty;
        // Native UTV channel lanes never enter OpenUtau exchange files.
        [YamlIgnore] public UTrackAutomation Automation {
            get => automation;
            internal set => automation = value;
        }

        public List<UExpressionDescriptor> TrackExpressions { get; set; } = new List<UExpressionDescriptor>();
        [YamlIgnore] public UExpressionDescriptor VoiceColorExp { set; get; }
        public string? ExpressionGraph { get; set; }
        [YamlIgnore] public UExpressionDescriptor VoiceColor2Exp { get; set; }
        public string[] VoiceColorNames { get; set; } = new string[] { "" };

        public UTrack() {
        }
        public UTrack(UProject project) {
            int trackCount = 0;
            if (project.tracks != null && project.tracks.Count > 0) {
                trackCount = project.tracks.Max(t => int.TryParse(t.TrackName.Replace("Track", ""), out int result) ? result : 0);
                if (project.tracks.Count > trackCount) {
                    trackCount = project.tracks.Count;
                }
            }
            TrackName = "Track" + (trackCount + 1);
        }
        public UTrack(string trackName) {
            TrackName = trackName;
        }

        // Copy the interpretation of notes without cloning the lead's mix,
        // effect rack or automation onto a newly arranged vocal part.
        internal UTrack CopyVoiceSettings(int number, string name) => new UTrack(name) {
            TrackNo = number,
            TrackColor = TrackColor,
            singer = singer, Singer = Singer,
            Phonemizer = ResolvePhonemizer(Phonemizer.Id, keepMissing: true),
            RendererSettings = RendererSettings.Clone(),
            TrackExpressions = TrackExpressions.Select(exp => exp.Clone()).ToList(),
            VoiceColorNames = VoiceColorNames.ToArray(),
            VoiceColorExp = VoiceColorExp?.Clone(),
            VoiceColor2Exp = VoiceColor2Exp?.Clone(),
            ExpressionGraph = ExpressionGraph,
        };

        /// <summary>Capture the note source without cloning sends, running effects
        /// or automation into another project via the arrangement clipboard.</summary>
        public UTrack CopySound(int number, string name) {
            var result = CopyVoiceSettings(number, name);
            result.Sound = Sound;
            return result;
        }

        /// <summary>Copy channel settings, never its running plug-ins. Native lanes
        /// and sends are immutable. Only a full track copy takes the song's lanes.</summary>
        public UTrack CopyChannel(int number, string name, bool includeAutomation = false) {
            var result = CopySound(number, name);
            result.Unknown = Unknown?.Copy();
            result.Volume = Volume;
            result.Pan = Pan;
            result.Mute = result.Muted = Mute;
            result.Routing = Routing;
            if (includeAutomation) result.Automation = Automation;
            result.MixFx = MixFx?.Clone();
            result.VstSlots = VstSlots.Select(slot => new VstPluginSlot(slot.SlotIndex) {
                PluginUid = slot.PluginUid,
                Bypassed = slot.Bypassed,
                StateData = slot.StateData?.ToArray(),
                ParameterValues = slot.ParameterValues == null ? null : new(slot.ParameterValues),
            }).ToList();
            result.EffectRack = EffectRack?.Select(item => new UTrackEffect {
                Kind = item.Kind, VstSlot = item.VstSlot, Settings = item.Settings?.Clone(),
            }).ToList();
            return result;
        }

        public bool TryGetExpDescriptor(UProject project, string abbr, out UExpressionDescriptor descriptor) {
            if (Singer is UTVocal.UTVSinger bank && bank.TryNoteParameter(abbr, out descriptor)) return true;
            if (abbr == Format.Ustx.CLR && VoiceColorExp != null) {
                descriptor = VoiceColorExp;
                return true;
            }
            var trackExp = TrackExpressions.FirstOrDefault(e => e.abbr == abbr);
            if (trackExp != null) {
                descriptor = trackExp;
                return true;
            } else if (project.expressions.TryGetValue(abbr, out descriptor)) {
                return true;
            }
            return false;
        }

        public List<UExpressionDescriptor> GetSupportedExps(UProject project) {
            var list = new List<UExpressionDescriptor>();
            if (RendererSettings.Renderer == null) {
                return list;
            }
            if (Singer is UTVocal.UTVSinger bank) {
                foreach (var key in bank.Capabilities.NoteKeys) {
                    if (TryGetExpDescriptor(project, key, out var control)) list.Add(control);
                }
            }
            var exps = project.expressions.Keys.Union(TrackExpressions.Select(exp => exp.abbr));
            foreach (var abbr in exps) {
                if (TryGetExpDescriptor(project, abbr, out var descriptor) && RendererSettings.Renderer.SupportsExpression(descriptor) && !list.Contains(descriptor)) {
                    list.Add(descriptor);
                }
            }
            return list;
        }

        public void OnSingerRefreshed() {
            if (Singer != null && Singer.Loaded && !SingerManager.Inst.Singers.ContainsKey(Singer.Id)) {
                Singer = USinger.CreateMissing(Singer.Id ?? Singer.Name);
            } else if (Singer is { Found: false } && Singer.Name?.StartsWith("UTVocal/", StringComparison.Ordinal) == true &&
                    SingerManager.Inst.Singers.TryGetValue(Singer.Name, out var bank) &&
                    bank is UTVocal.UTVSinger { Found: true } && bank.Id == Singer.Name) {
                // Reinstalling exactly the missing bank changes resource availability, not the document.
                Singer = bank;
            }
            VoiceColorExp = null;
        }

        internal void ValidateRenderer(UProject project) {
            RendererSettings ??= new URenderSettings();
            var saved = (RendererSettings.renderer, RendererSettings.resampler, RendererSettings.wavtool);
            RendererSettings.Validate(this);
            if (project.PreserveMissingRendererSettings && Singer?.Found != true) {
                // Resolve the runtime fallback while retaining the project settings for a missing bank.
                (RendererSettings.renderer,RendererSettings.resampler,RendererSettings.wavtool) = saved;
            } else if (project.PreserveMissingRendererSettings && RendererSettings.renderer == Renderers.CLASSIC) {
                // A machine without the selected tool can play through the fallback. Do not
                // replace its project ID with the fallback ID or invalidate prior undo steps.
                if (!string.IsNullOrEmpty(saved.resampler)) RendererSettings.resampler = saved.resampler;
                if (!string.IsNullOrEmpty(saved.wavtool)) RendererSettings.wavtool = saved.wavtool;
            }
        }

        public void Validate(ValidateOptions options, UProject project) {
            if (!UsesSinger) return;
            if (Singer != null && Singer.Found) {
                Singer.EnsureLoaded();
            }
            ValidateRenderer(project);
            if (project.expressions.TryGetValue(Format.Ustx.CLR, out var descriptor)) {
                if (VoiceColorExp == null && Singer != null && Singer.Found && Singer.Loaded) {
                    // 声库没有子库色时不要建 CLR 表达式：options 空数组 + max = -1 会让
                    // 之后所有按 CLR 取值/绘制的路径越界或除零（上游 0e74b8d2 崩溃修复）。
                    var colors = Singer.Subbanks.Select(subbank => subbank.Color).ToHashSet();
                    if (colors.Count > 0) {
                        VoiceColorExp = descriptor.Clone();
                        VoiceColorExp.options = colors.OrderBy(c => c).ToArray();
                        VoiceColorExp.max = VoiceColorExp.options.Length - 1;
                    }
                }
            }
        }

        public bool ValidateVoiceColor(out string[] oldColors, out string[] newColors) {
            bool discrepancy = false;
            oldColors = VoiceColorNames.ToArray();
            newColors = new string[0];

            if (Singer != null && Singer.Found && VoiceColorExp != null && VoiceColorExp.options.Length > 0) {
                newColors = VoiceColorExp.options.ToArray();

                if (VoiceColorNames.Length > 1) {
                    if (VoiceColorNames.Length != VoiceColorExp.options.Length) {
                        discrepancy = true;
                    } else {
                        for (int i = 0; i < VoiceColorNames.Length; i++) {
                            if (VoiceColorNames[i] != VoiceColorExp.options[i]) {
                                discrepancy = true;
                                break;
                            }
                        }
                    }
                }
                VoiceColorNames = VoiceColorExp.options.ToArray();
            }
            return discrepancy;
        }

        public void BeforeSave() {
            singer = Singer is { Found: false } && Singer.Name?.StartsWith("UTVocal/", StringComparison.Ordinal) == true
                ? Singer.Name : Singer?.Id;
            phonemizer = Phonemizer.Id;
            if (Singer != null && Singer.Found && VoiceColorExp != null && VoiceColorExp.options.Length > 0) {
                VoiceColorNames = VoiceColorExp.options.ToArray();
            } else {
                VoiceColorNames = new string[] { "" };
            }
        }

        // Keep the identity of a missing native plug-in without changing the existing
        // default phonemization fallback. Only registered factories may create plug-ins.
        sealed class MissingPhonemizer : DefaultPhonemizer {
            public override string Id { get; }
            internal MissingPhonemizer(string id) { Id = id; Name = id; Tag = "MISSING"; }
        }

        internal static Phonemizer ResolvePhonemizer(string? id, bool keepMissing) {
            try {
                if (!string.IsNullOrEmpty(id) && PhonemizerFactory.Get(id)?.Create() is { } registered) return registered;
            } catch (Exception e) {
                Log.Error(e, "Failed to load phonemizer {Phonemizer}", id);
            }
            if (id?.StartsWith("js:", StringComparison.Ordinal) == true) return new Js.MissingScriptPhonemizer(id);
            if (keepMissing && !string.IsNullOrEmpty(id)) return new MissingPhonemizer(id);
            return PhonemizerFactory.Get(typeof(DefaultPhonemizer)).Create();
        }

        public void AfterLoad(UProject project) {
            if (Phonemizer == null || !string.IsNullOrEmpty(phonemizer)) {
                Phonemizer = ResolvePhonemizer(phonemizer, project.PreserveMissingRendererSettings);
                phonemizer = null;
            }
            if (Singer == null && !string.IsNullOrEmpty(singer)) {
                Singer = SingerManager.Inst.GetSinger(singer);
                if (Singer == null) {
                    Singer = USinger.CreateMissing(singer);
                }
            }
            if (RendererSettings == null) {
                RendererSettings = new URenderSettings();
            }
            if (Singer != null && Singer.Found) {
                if (string.IsNullOrEmpty(RendererSettings.renderer)) {
                    RendererSettings.renderer = Renderers.GetDefaultRenderer(Singer.SingerType);
                }
            }
            TrackNo = project.tracks.IndexOf(this);
            if (!Solo && Mute) {
                Muted = true;
            }
        }
    }
}
