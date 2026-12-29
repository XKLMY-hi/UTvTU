using System;
using System.Collections.Generic;
using System.Linq;
using OpenUtau.Core.Ustx;
using Serilog;

namespace OpenUtau.Core.Format {
    /// <summary>Only the upstream USTX exchange model uses this upgrade sequence.</summary>
    public static class UstxMigrations {
        public readonly struct Step {
            /// <summary>项目版本低于此值时执行（即"迁移到该版本"）。</summary>
            public readonly Version To;
            public readonly Action<UProject> Apply;
            /// <summary>这一步做了什么（便于日志/排查）。</summary>
            public readonly string Description;

            public Step(Version to, Action<UProject> apply, string description) {
                To = to;
                Apply = apply;
                Description = description;
            }
        }

        /// <summary>上游基线迁移表（升序）。</summary>
        public static readonly IReadOnlyList<Step> UstxSteps = new List<Step> {
            new Step(new Version(0, 4), MigrateToV04, "acc 表达式 → atk（attack）"),
            new Step(new Version(0, 5), MigrateToV05, "歌词 \"...\" → \"+\""),
            new Step(new Version(0, 6), MigrateToV06, "bpm/beat_per_bar/beat_unit → tempos/time_signatures"),
            new Step(new Version(0, 7), MigrateToV07, "补齐 exp_selectors 长度"),
            new Step(new Version(0, 9), MigrateToV09, "无结构变化（占位，与上游 0.9 对齐）"),
            new Step(new Version(0, 10), MigrateToV10, "无结构变化（占位，与上游 0.10 对齐）"),
        };

        public static void Run(UProject project, Version? from = null) {
            Version version = from ?? project.ustxVersion ?? new Version(0, 0);
            foreach (var step in UstxSteps) {
                if (version < step.To) {
                    Log.Information($"Migrating USTX {version} → {step.To}: {step.Description}");
                    step.Apply(project);
                }
            }
        }

        private static void MigrateToV04(UProject project) {
            if (project.expressions.TryGetValue("acc", out var exp) && exp.name == "accent") {
                project.expressions.Remove("acc");
                exp.abbr = Ustx.ATK;
                exp.name = "attack";
                project.expressions[Ustx.ATK] = exp;
                project.parts
                    .Where(part => part is UVoicePart)
                    .Select(part => part as UVoicePart)
                    .SelectMany(part => part!.notes)
                    .SelectMany(note => note.phonemeExpressions)
                    .Where(pExp => pExp.abbr == "acc")
                    .ToList()
                    .ForEach(pExp => pExp.abbr = Ustx.ATK);
            }
            project.ValidateFull();
        }

        private static void MigrateToV05(UProject project) {
            project.parts
                .Where(part => part is UVoicePart)
                .Select(part => part as UVoicePart)
                .SelectMany(part => part!.notes)
                .Where(note => note.lyric.StartsWith("..."))
                .ToList()
                .ForEach(note => note.lyric = note.lyric.Replace("...", "+"));
            project.ValidateFull();
        }

        private static void MigrateToV06(UProject project) {
#pragma warning disable CS0612
            project.timeSignatures = new List<UTimeSignature> {
                new UTimeSignature(0, project.beatPerBar, project.beatUnit) };
            project.tempos = new List<UTempo> { new UTempo(0, project.bpm) };
#pragma warning restore CS0612
            project.ValidateFull();
        }

        private static void MigrateToV07(UProject project) {
            var expSelectors = new UProject().expSelectors;
            if (project.expSelectors.Length < expSelectors.Length) {
                for (int i = 0; i < project.expSelectors.Length; i++) {
                    expSelectors[i] = project.expSelectors[i];
                }
                project.expSelectors = expSelectors;
            }
        }

        /// <summary>0.9 → 0.10：上游这一档没有工程结构变化（新增的是表达式图等新键），保留占位。</summary>
        private static void MigrateToV10(UProject project) {
            // 无结构变化。上游新增的键由未知键透传保留（见 UstxYaml）。
        }

        private static void MigrateToV09(UProject project) {
            // 无结构变化（与上游 0.9 对齐）。
        }
    }
}
