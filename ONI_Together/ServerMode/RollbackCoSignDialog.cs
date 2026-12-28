#nullable enable
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.SharedUniverse;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// One dialog for the two things a player is asked mid-game (Protocol 41): signing a full rollback
    /// (<see cref="RollbackCoSignService.ClientActivePreview"/>) and the co-op outpost prompt
    /// (<see cref="OutpostCoOpService.LocalPendingPrompt"/>). Closing it answers neither; the chat commands keep working.
    /// Never touches the UI on a dedicated server.
    /// </summary>
    internal static class RollbackCoSignDialog
    {
        private const float DialogSortKey = 125f; // above the Quick SL dialog (120)
        private const float ContentWidth = 580f;
        /// <summary>Line width in half-width characters that fits <see cref="ContentWidth"/>; labels do not wrap by themselves.</summary>
        private const int WrapUnits = 80;

        private static readonly Color DangerColor = new Color(0.42f, 0.12f, 0.12f, 0.92f);
        private static readonly Color PromptColor = new Color(0.14f, 0.24f, 0.32f, 0.92f);

        private static GameObject? _dialog;
        private static PDialog? _spec;
        private static GameObject? _countdownLabelGo;
        private static string _shownCountdown = string.Empty;
        private static bool _openWhenPossible;

        public static bool IsOpen => _dialog != null;

        private static bool HasContent => RollbackCoSignService.ClientActivePreview != null || OutpostCoOpService.LocalPendingPrompt != null;

        // ---- entry points ----------------------------------------------------------------------

        /// <summary>Opens the dialog for the current rollback preview.</summary>
        public static void ShowCoSignPreview()
        {
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            Open();
        }

        /// <summary>Opens the dialog for the pending outpost prompt.</summary>
        public static void ShowOutpostPrompt()
        {
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            Open();
        }

        /// <summary>Votes changed, or the preview or prompt went away: redraws an open dialog, never opens a closed one.</summary>
        public static void Refresh()
        {
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            if (!HasContent)
                Close("nothing left to answer");
            else if (IsOpen)
                Rebuild();
        }

        /// <summary>Updates the countdown in place, so that the list keeps its scroll position.</summary>
        public static void Tick()
        {
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            try
            {
                if (_openWhenPossible && CanShow())
                    Open();
                if (_dialog == null)
                    return;
                if (!CanShow() || !HasContent)
                    Close("not in a session any more");
                else
                    UpdateCountdown();
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Updating the dialog failed: {ex.Message}");
            }
        }

        public static void Close(string why)
        {
            bool wasOpen = !DedicatedServerConfig.IsDedicatedProcess && IsOpen;
            _openWhenPossible = false;
            DestroyDialog();
            if (wasOpen)
                DebugConsole.Log($"[CoSign] Dialog closed ({why}).");
        }

        public static void OnSessionEnded()
        {
            _openWhenPossible = false;
            DestroyDialog();
        }

        // ---- building --------------------------------------------------------------------------

        private static bool CanShow() =>
            MultiplayerSession.InActiveSession && Game.Instance != null && Utils.IsInGame() && GameScreenManager.Instance != null;

        private static void Open()
        {
            _openWhenPossible = false;
            if (!HasContent)
                return;
            if (CanShow())
                Rebuild();
            else
                _openWhenPossible = true; // still loading: Tick opens it once the game is up
        }

        private static void Rebuild()
        {
            DestroyDialog();
            if (!CanShow())
                return;
            try
            {
                Build();
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Building the dialog failed: {ex}");
                DestroyDialog();
            }
        }

        private static void Build()
        {
            var preview = RollbackCoSignService.ClientActivePreview;
            var prompt = OutpostCoOpService.LocalPendingPrompt;
            var dialog = new PDialog("OniTogetherCoSign")
            {
                Title = preview != null ? "全宇宙回档联签" : "多人共管哨站",
                SortKey = DialogSortKey,
                DialogClosed = _ => Forget(),
            };
            var canvas = GameScreenManager.Instance != null ? GameScreenManager.Instance.ssOverlayCanvas : null;
            dialog.Parent = canvas != null ? canvas : PDialog.GetParentObject();

            var body = dialog.Body;
            body.Direction = PanelDirection.Vertical;
            body.Alignment = TextAnchor.UpperLeft;
            body.Spacing = 8;
            if (preview != null)
                AddPreview(body, preview, compact: prompt != null || Screen.height < 720);
            if (prompt != null)
                AddPrompt(body, prompt);

            var footer = Row("Footer", TextAnchor.MiddleCenter);
            footer.AddChild(MakeButton("Close", "关闭", pink: false, onClick: () => Close("close button")));
            body.AddChild(footer);

            _spec = dialog;
            _dialog = dialog.Build();
            if (_dialog != null && _dialog.TryGetComponent(out KScreen screen))
            {
                screen.ConsumeMouseScroll = true; // the wheel scrolls the list, not the camera behind it
                screen.Activate();
            }
        }

        private static void AddPreview(PPanel body, CoSignPreviewSummary preview, bool compact)
        {
            body.AddChild(Label("Target", $"{RollbackCoSignRules.FormatTierBadge(preview.Tier)}{preview.DisplayCheckpoint}", PUITuning.Fonts.UILightStyle));
            var details = new StringBuilder();
            if (!compact)
                details.Append(RollbackCoSignRules.FormatTierDescription(preview.Tier)).Append('\n');
            details.Append("发起人：").Append(RollbackCoSignRules.FormatRequester(preview));
            if (!string.IsNullOrWhiteSpace(preview.Reason))
                details.Append("\n原因：").Append(preview.Reason);
            if (preview.CheckpointFileName.Length > 0 && preview.CheckpointFileName != preview.DisplayCheckpoint)
                details.Append("\n检查点文件：").Append(preview.CheckpointFileName);
            if (preview.AffectedWorldNames.Count > 0)
                details.Append("\n影响星球：").Append(string.Join("、", preview.AffectedWorldNames));
            body.AddChild(Label("Details", details.ToString(), PUITuning.Fonts.TextLightStyle));

            var floor = preview.OfflineFloor;
            if (floor != null && (floor.HasViolation || preview.HostEmergencyOverride))
            {
                var banner = Box("OfflineFloor", DangerColor);
                banner.AddChild(Label("OfflineFloorText", preview.HostEmergencyOverride
                    ? RollbackCoSignRules.FormatHostEmergencyWarning(floor, preview.DisplayCheckpoint)
                    : RollbackCoSignRules.FormatOfflineFloorBlocked(floor), PUITuning.Fonts.UILightStyle));
                body.AddChild(banner);
            }

            body.AddChild(BuildImpactList(preview));

            bool waiting = preview.Phase == CoSignSessionPhase.AwaitingApprovals;
            if (waiting)
            {
                _shownCountdown = CountdownText();
                body.AddChild(Label("Countdown", _shownCountdown, PUITuning.Fonts.UILightStyle).AddOnRealize(go => _countdownLabelGo = go));
            }

            var own = RollbackCoSignService.FindLocalImpact();
            bool isRequester = RollbackCoSignService.IsLocalRequester();
            bool mustSign = own != null && own.RequiresVote;
            var buttons = Row("VoteButtons", TextAnchor.MiddleCenter);
            if (waiting && isRequester)
            {
                buttons.AddChild(MakeButton("Cancel", "取消回档", pink: false, onClick: () => Vote(CoSignVoteDecision.Decline)));
            }
            else if (waiting && mustSign)
            {
                if (own!.Vote == CoSignVoteState.Approved)
                    buttons.AddChild(Label("Signed", "你已同意，正在等待其他玩家。", PUITuning.Fonts.TextLightStyle));
                else
                    buttons.AddChild(MakeButton("Approve", "同意回档", pink: true, onClick: () => Vote(CoSignVoteDecision.Approve)));
                buttons.AddChild(MakeButton("Decline", "拒绝回档", pink: false, onClick: () => Vote(CoSignVoteDecision.Decline)));
            }
            else
            {
                buttons.AddChild(Label("NoVote", waiting ? "你没有进度损失，不需要联签。" : "现在不能投票。", PUITuning.Fonts.TextLightStyle));
            }
            body.AddChild(buttons);
        }

        /// <summary>One row per player: what they lose and how they voted.</summary>
        private static IUIComponent BuildImpactList(CoSignPreviewSummary preview)
        {
            var list = new PPanel("Impacts")
            {
                Direction = PanelDirection.Vertical,
                Alignment = TextAnchor.UpperLeft,
                Spacing = 4,
                FlexSize = new Vector2(1f, 0f),
            };
            if (preview.Impacts.Count == 0)
                list.AddChild(Label("NoImpact", "没有玩家损失进度。", PUITuning.Fonts.TextLightStyle));
            for (int i = 0; i < preview.Impacts.Count; i++)
                list.AddChild(Label("Impact_" + i, RollbackCoSignRules.FormatImpactRow(preview.Impacts[i]), PUITuning.Fonts.TextLightStyle));

            var scroll = new PScrollPane("ImpactScroll")
            {
                Child = list,
                ScrollHorizontal = false,
                ScrollVertical = true,
                AlwaysShowVertical = preview.Impacts.Count > 5,
                TrackSize = 8f,
                FlexSize = new Vector2(1f, 0f),
            };
            float height = Mathf.Clamp(Screen.height - 420f, 120f, 260f);
            scroll.AddOnRealize(go =>
            {
                var element = go.AddOrGet<UnityEngine.UI.LayoutElement>();
                element.minWidth = ContentWidth;
                element.minHeight = 90f;
                element.preferredHeight = height;
            });
            return scroll;
        }

        private static void AddPrompt(PPanel body, OutpostArrivalPrompt prompt)
        {
            var box = Box("OutpostPrompt", PromptColor);
            box.AddChild(Label("PromptTitle", OutpostCommandRules.FormatArrivalPromptTitle(prompt), PUITuning.Fonts.UILightStyle));
            box.AddChild(Label("PromptBody", OutpostCommandRules.FormatArrivalPromptBody(prompt), PUITuning.Fonts.TextLightStyle));
            var buttons = Row("PromptButtons", TextAnchor.MiddleCenter);
            buttons.AddChild(MakeButton("PromptAccept",
                prompt.Kind == OutpostArrivalPromptKind.OwnerInviteVisitor ? "一键邀请共管" : "接受共管邀请",
                pink: true, onClick: () => OutpostCoOpService.ClientAcceptPrompt()));
            buttons.AddChild(MakeButton("PromptLater", "暂不处理", pink: false, onClick: OutpostCoOpService.ClientDismissPrompt));
            box.AddChild(buttons);
            body.AddChild(box);
        }

        // ---- helpers ---------------------------------------------------------------------------

        private static void Vote(CoSignVoteDecision decision) => RollbackCoSignService.ClientSubmitVote(decision);

        private static string CountdownText() =>
            $"剩余确认时间：{RollbackCoSignRules.FormatCountdown(RollbackCoSignService.ClientRemainingSeconds)}";

        private static void UpdateCountdown()
        {
            if (_countdownLabelGo == null)
                return;
            string text = CountdownText();
            if (text == _shownCountdown)
                return;
            _shownCountdown = text;
            var label = _countdownLabelGo.GetComponentInChildren<LocText>();
            if (label != null)
                label.SetText(text);
        }

        private static PPanel Row(string name, TextAnchor alignment) => new PPanel(name)
        {
            Direction = PanelDirection.Horizontal,
            Alignment = alignment,
            Spacing = 10,
            FlexSize = new Vector2(1f, 0f),
        };

        private static PPanel Box(string name, Color color) => new PPanel(name)
        {
            Direction = PanelDirection.Vertical,
            Alignment = TextAnchor.UpperLeft,
            Spacing = 6,
            Margin = new RectOffset(8, 8, 6, 6),
            BackColor = color,
            FlexSize = new Vector2(1f, 0f),
        };

        private static PLabel Label(string name, string text, TextStyleSetting style) =>
            new PLabel(name) { Text = Wrap(text), TextStyle = style, TextAlignment = TextAnchor.MiddleLeft };

        private static PButton MakeButton(string name, string text, bool pink, System.Action onClick)
        {
            var button = new PButton(name)
            {
                Text = text,
                Margin = new RectOffset(12, 12, 6, 6),
                OnClick = _ =>
                {
                    try { onClick(); }
                    catch (System.Exception ex) { DebugConsole.LogWarning($"[CoSign] Button '{name}' failed: {ex}"); }
                },
            };
            if (pink) button.SetKleiPinkStyle(); else button.SetKleiBlueStyle();
            return button;
        }

        /// <summary>Breaks long lines; a Chinese character counts as two half-width ones.</summary>
        private static string Wrap(string text)
        {
            var sb = new StringBuilder(text.Length + 8);
            int width = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\n')
                {
                    width = 0;
                    sb.Append(ch);
                    continue;
                }
                int units = ch < 0x1100 ? 1 : 2;
                if (width + units > WrapUnits && !char.IsLowSurrogate(ch))
                {
                    sb.Append('\n');
                    width = 0;
                }
                width += units;
                sb.Append(ch);
            }
            return sb.ToString();
        }

        /// <summary>The player closed the dialog (X or Escape): the preview and the prompt stay open for the chat commands.</summary>
        private static void Forget()
        {
            _spec = null;
            _dialog = null;
            _countdownLabelGo = null;
            _shownCountdown = string.Empty;
        }

        private static void DestroyDialog()
        {
            var spec = _spec;
            var dialog = _dialog;
            Forget();
            if (DedicatedServerConfig.IsDedicatedProcess)
                return;
            try
            {
                if (spec != null)
                    spec.DialogClosed = null;
                if (dialog == null)
                    return;
                if (dialog.TryGetComponent(out KScreen screen) && screen.IsActive())
                    screen.Deactivate();
                else
                    UnityEngine.Object.Destroy(dialog);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[CoSign] Closing the dialog failed: {ex.Message}");
            }
        }
    }
}
