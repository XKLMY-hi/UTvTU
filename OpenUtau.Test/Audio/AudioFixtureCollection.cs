using System.IO;
using System.Threading.Tasks;
using OpenUtau.Core;
using OpenUtau.Core.Format;
using OpenUtau.Test.TestSupport;
using Xunit;

namespace OpenUtau.Test.Audio {
    /// <summary>
    /// W7 音频验收装置的测试集合：**串行执行**（与其它集合也不并行）。
    ///
    /// 原因：这些用例会装配产品级全局单例——<c>DocManager.Project</c>/调度器、
    /// <c>PhonemizerRunner</c>、<c>VstPluginManager.Bridge</c>（假 VST）、
    /// <c>ToolsManager</c> 等。并行运行会与仓库里其它共享单例的用例互相干扰。
    ///
    /// 每个渲染会话用 DocManagerTestSetup 独立接线并恢复线程态。
    /// 集合级守卫只维护跨用例的临时声库和文件。
    /// </summary>
    [CollectionDefinition("AudioFixture", DisableParallelization = true)]
    public class AudioFixtureCollection : ICollectionFixture<AudioGlobalStateGuard> { }

    [Collection("AudioFixture")]
    public class AudioDispatcherTests {
        [Fact]
        public void PhonemizerSessionsReturnToTheirOwnCaller() {
            var doc = DocManager.Inst;
            using var outer = DocManagerTestSetup.EnterScopedDispatcher(installScheduler: false);
            var original = doc.Project;
            var previous = doc.PhonemizerRunner;
            var scheduler = doc.MainScheduler;
            var dispatcher = DocManagerTestSetup.Snapshot();
            try {
                for (int i = 0; i < 2; i++) {
                    var project = Ustx.Create();
                    using (ClassicRenderSetup.StartPhonemizer(project)) {
                        Assert.Same(TaskScheduler.Default, doc.MainScheduler);
                        Assert.NotSame(previous, doc.PhonemizerRunner);
                        Assert.Same(project, doc.Project);
                    }
                    Assert.Equal(dispatcher, DocManagerTestSetup.Snapshot());
                    Assert.Same(scheduler, doc.MainScheduler);
                    Assert.Same(previous, doc.PhonemizerRunner);
                }
            } finally { doc.ExecuteCmd(new LoadProjectNotification(original)); }
        }
    }

    /// <summary>集合范围的全局态守卫：集合跑完即还原测试改过的进程级字段。</summary>
    public sealed class AudioGlobalStateGuard : System.IDisposable {
        readonly bool singerWasRegistered;

        public AudioGlobalStateGuard() {
            // 集合开始前是否已存在 W7 伪声库条目（通常没有；若已有说明是别人装的，不动）
            singerWasRegistered = OpenUtau.Core.SingerManager.Inst.Singers.ContainsKey(DummyVoicebank.FolderName);
        }

        public void Dispose() {
            // 本集合用例会把伪声库塞进**进程级** SingerManager.Inst.Singers
            // （UstxpFixtureTests 等）——集合结束若不摘掉，之后运行的用例会看到一个指向
            // %TEMP% 的假歌手（加载/搜索路径都可能命中）。只摘自己装的那个。
            if (!singerWasRegistered) {
                OpenUtau.Core.SingerManager.Inst.Singers.Remove(DummyVoicebank.FolderName);
            }
            // **清掉本集合在 %TEMP% 里留下的装置产物**（W26）：`%TEMP%` 跨分支、跨轮次共享，
            // 残留的伪声库/渲染产物会被**下一次**跑（甚至别的分支的装置）当成自己的成品复用，
            // 表现就是"失败成员随轮次漂移"。用例内部已改成每次重建，这里再把痕迹擦掉，
            // 两件事合起来才能保证"同一份代码每一轮的输入完全相同"。
            CleanupTempRoot(Path.Combine(Path.GetTempPath(), "w14-evidence"));
            CleanupTempRoot(Path.Combine(Path.GetTempPath(), "w7-audio-fixture"));
        }

        /// <summary>尽力删除装置临时目录；删不掉（被声库监视器/杀软占用）只记诊断，不算失败。</summary>
        static void CleanupTempRoot(string path) {
            try {
                if (System.IO.Directory.Exists(path)) {
                    System.IO.Directory.Delete(path, recursive: true);
                }
            } catch (System.Exception e) {
                System.Console.WriteLine($"[W26] 临时装置目录未能清理（不影响用例判定）：{path} — {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
