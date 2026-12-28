using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Automation;

internal sealed class DesktopSignInRequiredException : Exception
{
    internal DesktopSignInRequiredException() : base("Codex requires native sign-in.") { }
}

// Read only control metadata. Never reads text/value patterns or conversation contents.
internal static class ConversationReadiness
{
    private static readonly HashSet<string> ChatGptEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Sign in with ChatGPT", "Continue with ChatGPT", "Continue to sign in",
        "使用 ChatGPT 登录", "通过 ChatGPT 登录", "使用 ChatGPT 登入", "使用 ChatGPT 继续", "继续登录"
    };
    private static readonly HashSet<string> OtherEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Use an API key", "Use API key", "Enter API key", "Sign in with an API key", "OpenAI API Key",
        "Sign in another way", "More sign-in options",
        "使用 API 密钥", "使用 API key", "输入 API 密钥", "使用 API 密钥登录", "OpenAI API 密钥",
        "使用其他方式登录", "通过其他方式登录", "更多登录选项"
    };
    private static readonly HashSet<string> AuthHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "Sign in to ChatGPT", "Log in or sign up", "Sign in another way", "登录 ChatGPT", "登录或注册", "通过其他方式登录"
    };
    private static readonly HashSet<string> ApiLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "OpenAI API key", "OpenAI API 密钥"
    };
    private static readonly HashSet<string> CancelEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Cancel", "取消" };
    private static readonly Condition CandidateControls = CreateCandidateControls();

    private static Condition CreateCandidateControls()
    {
        // Filter login labels in the provider, rather than reading every button
        // or text node in a long conversation on each readiness probe.
        var buttons = new List<Condition>();
        foreach (var names in new[] { ChatGptEntries, OtherEntries, CancelEntries })
            foreach (string name in names)
                buttons.Add(new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase));
        var labels = new List<Condition>();
        foreach (var names in new[] { AuthHeadings, ApiLabels })
            foreach (string name in names)
                labels.Add(new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase));
        return new AndCondition(
            new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new AndCondition(new OrCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink)), new OrCondition(buttons.ToArray())),
                new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text), new OrCondition(labels.ToArray()))),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true),
            new PropertyCondition(AutomationElement.IsPasswordProperty, false));
    }

    internal static bool IsReady(IntPtr window)
    {
        try
        {
            LauncherTrace.Log("UIA FromHandle start");
            var root = AutomationElement.FromHandle(window);
            LauncherTrace.Log("UIA FindAll start");
            var candidates = root.FindAll(TreeScope.Descendants, CandidateControls);
            LauncherTrace.Log("UIA candidates=" + candidates.Count);
            bool chatGptEntry = false, otherEntry = false, authHeading = false, apiLabel = false, cancelEntry = false;
            foreach (AutomationElement candidate in candidates)
            {
                var info = candidate.Current;
                if (info.IsOffscreen) continue;
                string name = info.Name.Trim();
                if (info.ControlType == ControlType.Button || info.ControlType == ControlType.Hyperlink || info.ControlType == ControlType.Text)
                {
                    if (info.BoundingRectangle.Width <= 0 || info.BoundingRectangle.Height <= 0) continue;
                    if (info.ControlType == ControlType.Text)
                    {
                        authHeading |= AuthHeadings.Contains(name);
                        apiLabel |= ApiLabels.Contains(name);
                    }
                    else
                    {
                        chatGptEntry |= ChatGptEntries.Contains(name);
                        otherEntry |= OtherEntries.Contains(name);
                        cancelEntry |= CancelEntries.Contains(name);
                    }
                    continue;
                }
                if (!info.IsKeyboardFocusable || info.BoundingRectangle.Width < 200 || info.BoundingRectangle.Height <= 0) continue;
                name = name.ToLowerInvariant();
                string id = info.AutomationId.ToLowerInvariant();
                string className = info.ClassName.ToLowerInvariant();
                if (id.Contains("prompt") || id.Contains("composer") || className.Contains("prosemirror") ||
                    name.Contains("message codex") || name.Contains("ask codex") ||
                    name.Contains("follow-up") || name.Contains("follow up") ||
                    name.Contains("询问") || name.Contains("发送消息") || name.Contains("后续问题")) return true;
            }
            if ((chatGptEntry || authHeading) && otherEntry || apiLabel && cancelEntry)
                throw new DesktopSignInRequiredException();
            return false;
        }
        catch (ElementNotAvailableException) { LauncherTrace.Log("UIA renderer replaced"); return false; } // Renderer replaced; retry next poll.
        catch (COMException) { LauncherTrace.Log("UIA provider unavailable"); return false; } // Provider starting or rebuilding its tree.
    }
}
