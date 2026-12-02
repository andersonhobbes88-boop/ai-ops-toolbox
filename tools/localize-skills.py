#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
把技能 SKILL.md 的英文 description 换成中文（保留英文技能名和触发词）。

用法：
    python localize-skills.py            # 应用中文描述
    python localize-skills.py --revert   # 还原成备份的英文版
    python localize-skills.py --check    # 只看哪些还是英文，不改

为什么需要它：
    skills 更新（npx skills update / 工具箱的"更新飞书 CLI+技能"）会把 SKILL.md
    覆盖回英文版。更新完重跑一次这个脚本即可恢复中文。

改动范围：
    只改 frontmatter 里的 description 一行，其余字节不动。
"""

import os
import re
import sys
import shutil

# Windows 控制台默认 GBK，强制用 UTF-8 输出中文
try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

SKILLS_ROOT = os.path.join(os.path.expanduser("~"), ".agents", "skills")

# name -> 中文 description（保留必要的英文触发词，保证模型路由准确）
LOCALIZED = {
    "accessibility": "按 WCAG 2.2 标准审查并改进网页无障碍性。当用户提到「无障碍」「a11y 审查」「WCAG 合规」「读屏支持」「键盘导航」或「让它可访问」时使用。",
    "find-skills": "帮用户发现和安装技能。当用户问「怎么做 X」「有没有做 X 的技能」「有没有能……的技能」，或想扩展能力时使用。",
    "frontend-design": "新建或改造界面时，给出有辨识度、有意图的视觉设计指导。涵盖审美方向、字体排版，以及如何避免做成一眼就看出来的模板默认样式。",
    "grilling": "对用户的方案、决策或想法进行不留情面的追问，用来压力测试思路。当用户想被「拷问」，或说出 grill 相关的触发词时使用。",
    "hyperframes": "用 HyperFrames（HTML 渲染成视频）制作、编辑、加动画或渲染视频前必须先读。覆盖发布会短片、讲解视频、MV、图表、地图、竖版视频、标题卡、字幕和叠加层，包含渲染约定、工作流程和各类视频要点。",
    "shadcn-ui": "使用 shadcn/ui 组件库集成和构建应用的专家指导，涵盖组件查找、安装、定制和最佳实践。",
    "ui-ux-pro-max": "Web、移动端和桌面端的 UI/UX 设计智能。在设计、构建、审查或修复界面时使用，涵盖页面、组件、设计系统、无障碍、交互、响应式布局、排版、配色、图表以及各技术栈的 UI 实现。内置可检索数据：80 种风格（51 种可用）、194 套产品配色与推理画像、74 组字体搭配、141 条 UX 准则、105 个图标、20 个 GSAP 预设、25 种图表类型、23 个技术栈。",
    "web-design-guidelines": "按 Web 界面规范审查 UI 代码。当用户说「审查我的 UI」「检查无障碍」「审查设计」「检查 UX」「对照最佳实践检查我的网站」时使用。",
    "lark-event": "飞书实时事件监听与订阅：用 lark-cli event consume <EventKey> 以 NDJSON 流式输出事件，覆盖 IM 消息与表情回复、群变更、审批状态、任务更新、会议开始/加入/结束、妙记生成、白板更新、云文档评论提醒等。适用于机器人、实时消息处理、长驻订阅、流式 webhook。支持 --max-events / --timeout 限制运行时长。",
    "lark-shared": "lark-cli 的配置与认证：auth login/status/logout、用户身份与机器人身份的区别、业务域权限（--domain）、缺失的 scope、撤销授权，以及 _notice JSON 的处理。",
}


def find_description_line(lines):
    """返回 (起始行号, 结束行号, 原 description 文本)；多行写法返回 None。"""
    for i, line in enumerate(lines):
        if i > 60:
            break
        if line.startswith("description:"):
            value = line[len("description:"):].strip()
            if value in (">", "|", ">-", "|-"):
                # 多行折叠写法，跳过（这些通常是中文的）
                return None
            j = i
            while value.endswith("\\"):
                j += 1
                if j >= len(lines):
                    break
                value = value[:-1] + " " + lines[j].strip()
            return (i, j, value)
    return None


def do_localize(dry_run=False, revert=False):
    changed, skipped, missing = [], [], []

    for name, zh in sorted(LOCALIZED.items()):
        path = os.path.join(SKILLS_ROOT, name, "SKILL.md")
        bak = path + ".en.bak"
        if not os.path.exists(path):
            missing.append(name)
            continue

        if revert:
            if os.path.exists(bak):
                shutil.copy2(bak, path)
                changed.append((name, "已还原英文"))
            else:
                skipped.append((name, "没有备份"))
            continue

        if os.path.exists(bak) is False:
            shutil.copy2(path, bak)  # 首次备份英文原文

        with open(path, encoding="utf-8") as f:
            text = f.read()
        lines = text.split("\n")

        hit = find_description_line(lines)
        if hit is None:
            skipped.append((name, "description 是多行写法，跳过"))
            continue

        start, end, old = hit
        if re.search(r"[\u4e00-\u9fff]", old):
            skipped.append((name, "已经是中文"))
            continue

        # 用双引号包裹；内容里的半角双引号换成中文引号，避免破坏 YAML
        safe = zh.replace('"', "「").replace("\\", "\\\\")
        new_line = 'description: "%s"' % safe

        if dry_run:
            changed.append((name, "待替换（%d 字符 → %d 字符）" % (len(old), len(zh))))
            continue

        new_lines = lines[:start] + [new_line] + lines[end + 1:]
        with open(path, "w", encoding="utf-8", newline="") as f:
            f.write("\n".join(new_lines))
        changed.append((name, "已替换"))

    return changed, skipped, missing


def main():
    dry = "--check" in sys.argv
    revert = "--revert" in sys.argv

    if not os.path.isdir(SKILLS_ROOT):
        print("找不到技能目录：%s" % SKILLS_ROOT)
        return 1

    changed, skipped, missing = do_localize(dry_run=dry, revert=revert)

    print("技能目录：%s" % SKILLS_ROOT)
    print("=" * 60)
    if dry:
        print("模式：只检查，不修改\n")
    elif revert:
        print("模式：还原英文\n")
    else:
        print("模式：本地化为中文\n")

    if changed:
        print("已处理 %d 个：" % len(changed))
        for n, why in changed:
            print("  [OK] %-24s %s" % (n, why))
    if skipped:
        print("\n跳过 %d 个：" % len(skipped))
        for n, why in skipped:
            print("  - %-24s %s" % (n, why))
    if missing:
        print("\n未安装 %d 个（不影响）：%s" % (len(missing), "、".join(missing)))

    print("\n提示：技能描述在 Pi 启动时读取，改完需要新开会话才能看到中文。")
    print("     英文原文备份在同目录的 SKILL.md.en.bak。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
