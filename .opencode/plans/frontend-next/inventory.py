"""Build a read-only source index for the Windows frontend migration."""
from collections import Counter
from pathlib import Path
import re
import subprocess
import sys

BASE = "60a68815d7bf4cecfca94e598d63878307bc4bb9"
ROOT = Path(__file__).resolve().parents[3]
OUTPUT = Path(__file__).with_name("inventory.md")


def git(*args, data=None):
    return subprocess.check_output(["git", *args], cwd=ROOT, input=data)


def sources():
    # Read the original Git objects even after legacy files have been deleted.
    paths = git("ls-tree", "-r", "--name-only", BASE, "OpenUtau", "UTvTU.DawUI",
                "UTvTU.Md3", "OpenUtau.Test/App").decode().splitlines()
    paths = [p for p in paths if p.endswith((".cs", ".axaml"))]
    requests = "".join(f"{BASE}:{p}\n" for p in paths).encode()
    data = git("cat-file", "--batch", data=requests)
    offset = 0
    for path in paths:
        end = data.index(b"\n", offset)
        _, kind, size = data[offset:end].split()
        assert kind == b"blob"
        offset = end + 1
        yield path, data[offset:offset + int(size)].decode("utf-8-sig")
        offset += int(size) + 1
    assert offset == len(data)


def link(path, line=1, title=None):
    url = f"https://github.com/XKLMY-hi/UTvTU/blob/{BASE}/{path}#L{line}"
    return f"[{title or path}]({url})"


def build():
    files = dict(sources())
    app = {p: s for p, s in files.items() if not p.startswith("OpenUtau.Test/")}
    registry = "OpenUtau/Commands/CommandRegistry.cs"
    src = files[registry].split("All = new[] {", 1)[1].split("};", 1)[0]
    commands = re.findall(r'^\s*Cmd\("([^"]+)",(.*?)(?=^\s*Cmd\("|\Z)', src, re.M | re.S)
    assert len(commands) == len(set(k for k, _ in commands)) == 27
    out = ["# 旧前端源代码索引", "", f"固定版本 {BASE[:8]}。由 inventory.py 读取 Git 对象生成，链接指向迁移前的实现。",
           "", "## Windows 窗口命令", "", "|稳定 ID|默认键|分派|调用|", "|---|---|---|---|"]
    for key, block in commands:
        block = re.sub(r"//.*", "", block)
        match = re.search(r"new KeyGesture\(Key\.(\w+)(?:, ([^)]+))?\)", block)
        gesture = "无"
        if match:
            name, mod = match.groups()
            mod = (mod or "").replace("PrimaryModifier", "Ctrl").replace("KeyModifiers.", "")
            gesture = "+".join(filter(None, [*mod.split(" | "), re.sub(r"^D(\d)$", r"\1", name)]))
        else:
            assert "Tools, null" in block
        scope = "遮罩" if "CommandScope.Overlay" in block else "优先" if "preFocus: true" in block else "常规"
        call = re.search(r"w\.(Window|Editing)\.(\w+)\((.*?)\)", block)
        line = files[registry].split(f'Cmd("{key}"')[0].count("\n") + 1
        out.append(f"|{link(registry, line, key)}|{gesture}|{scope}|{call[1]}.{call[2]}({call[3]})|")

    out += ["", "## 输入入口", "", "按文件列出键值、手势与指针事件的源码行。包括显示提示和焦点判断，不能据此推断全部按键均可执行。连续出现的命中合并为一处。", "",
            "|文件|键盘及菜单|指针、滚轮与拖放|", "|---|---|---|"]
    for path, text in app.items():
        hits = [[], []]
        for i, line in enumerate(text.splitlines(), 1):
            if line.strip().startswith(("//", "<!--")):
                continue
            for n, pattern in enumerate([r"\bKey\.\w+|KeyDown|KeyUp|KeyGesture|InputGesture|HotKey|KeyBinding",
                                         r"Pointer(Pressed|Released|Moved|Wheel|CaptureLost)|DoubleTapped|DragOver|DragDrop|Drop="]):
                if re.search(pattern, line):
                    hits[n].append(i)
        if any(hits):
            def refs(nums):
                return " ".join(link(path, i, str(i)) for i in nums if i - 1 not in nums) or "—"
            out.append(f"|{path}|{refs(hits[0])}|{refs(hits[1])}|")

    patterns = {
        "UI": r"\bAvalonia\b|ThemeManager|WindowEx|FilePicker|MessageBox",
        "主题": r"Md3|md3\.|ColorPool|ThemeManager|ThemeVariant",
        "文档": r"DocManager\.Inst",
        "编辑": r"\.(?:ExecuteCmd|StartUndoGroup|EndUndoGroup|RollBackUndoGroup)\(",
        "播放": r"PlaybackManager\.Inst",
        "总线": r"MessageBus\.Current",
        "偏好": r"Preferences\.Default",
        "生命周期": r"\.Subscribe\(|DispatcherTimer|OnDetachedFromVisualTree|Dispose\(",
    }
    rows, counts = [], Counter()
    for path, text in app.items():
        code = re.sub(r"<!--.*?-->", "", text, flags=re.S)
        code = re.sub(r"(?m)^\s*//.*$", "", code)
        tags = [tag for tag, pattern in patterns.items() if re.search(pattern, code)]
        if path.startswith(("OpenUtau/Views/", "OpenUtau/Controls/", "OpenUtau/ViewModels/")) and path.endswith(".cs"):
            counts.update(tags)
        rows.append(f"|{link(path)}|{len(text.splitlines())}|{'、'.join(tags) or '—'}|")
    out += ["", "## 依赖线索", "", "Views、Controls、ViewModels 的 C# 文件命中数（可重叠）",
            "", "、".join(f"{k} {counts[k]}" for k in patterns), "",
            "按下列模式查找直接引用，省略整行 C# 注释和 XML 注释。结果包含通知、字符串及间接线索，不代表调用次数或运行时可达性。", ""]
    out += [f"- {k} " + chr(96) + v + chr(96) for k, v in patterns.items()]
    out += ["", f"## 应用与组件源文件（{len(rows)}）", "", "|路径|行数|命中|", "|---|---:|---|", *rows,
            "", "## 旧版应用层回归用例文件", ""]
    out += ["- " + link(p) for p in files if p.startswith("OpenUtau.Test/")]
    return "\n".join(out) + "\n"


if __name__ == "__main__":
    content = build()
    if sys.argv[1:] == ["--check"]:
        if OUTPUT.read_text(encoding="utf-8") != content:
            raise SystemExit("inventory.md differs from baseline")
    elif len(sys.argv) == 1:
        OUTPUT.write_bytes(content.encode())
    else:
        raise SystemExit("usage: inventory.py [--check]")
