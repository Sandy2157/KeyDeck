using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using DeskLink.Core;

namespace DeskLink
{
    internal sealed class HotkeyDialog : Form
    {
        private readonly TextBox _label;
        private readonly TextBox _combo;
        private readonly CheckBox _enabled;
        private readonly Panel _actions;
        private readonly List<Panel> _actionCards = new List<Panel>();
        private readonly Label _status;
        private readonly HotkeyBinding _editing;
        private readonly IList<HotkeyBinding> _allHotkeys;
        private Panel _dragCard;
        private Point _dragStart;
        private int _dragStartContentY;
        private int _dragOriginalContentTop;
        private bool _dragging;
        private int _insertIndex = -1;
        private System.Windows.Forms.Timer _dragScrollTimer;

        public HotkeyBinding Result { get; private set; }
        public Func<HotkeyBinding, string> Validator { get; set; }

        public HotkeyDialog(HotkeyBinding existing, string defaultLabel = null, IList<HotkeyBinding> allHotkeys = null)
        {
            _editing = existing ?? new HotkeyBinding();
            _allHotkeys = allHotkeys ?? new List<HotkeyBinding>();
            if (existing == null)
            {
                _editing.Combo = "ctrl+alt+";
                if (!string.IsNullOrWhiteSpace(defaultLabel)) _editing.Label = defaultLabel;
            }
            if (_editing.Protected) _editing.Enabled = true;
            Text = existing == null ? "添加快捷键" : "编辑快捷键";
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(720, 660);
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(245, 247, 251);

            var nameLabel = new Label { Text = "名称", Left = 20, Top = 14, AutoSize = true };
            Controls.Add(nameLabel);
            _label = new TextBox { Left = 20, Top = 40, Width = 280, Text = _editing.Label };
            Controls.Add(_label);

            var comboLabel = new Label { Text = "快捷键", Left = 330, Top = 14, AutoSize = true };
            Controls.Add(comboLabel);
            _combo = new TextBox { Left = 330, Top = 40, Width = 220, Text = _editing.Combo };
            Controls.Add(_combo);
            var comboHint = new Label
            {
                Text = "如 ctrl+alt+1",
                Left = 560,
                Top = 44,
                Width = 120,
                AutoSize = false,
                ForeColor = Color.FromArgb(107, 114, 128)
            };
            Controls.Add(comboHint);

            var actionTitle = new Label { Text = "触发后的动作（按顺序执行，至少一个）", Left = 20, Top = 112, AutoSize = true };
            Controls.Add(actionTitle);

            _enabled = new CheckBox
            {
                Text = "启用",
                Left = actionTitle.Right + 18,
                Top = actionTitle.Top - 2,
                Width = 90,
                Checked = _editing.Enabled
            };
            Controls.Add(_enabled);

            _actions = new BufferedPanel
            {
                Left = 20,
                Top = 138,
                Width = 680,
                Height = 436,
                AutoScroll = true,
                BackColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(6)
            };
            _actions.Resize += (s, e) => RelayoutActionCards();
            Controls.Add(_actions);

            // Continuous auto-scroll while the pointer is held near an edge;
            // relying on mouse-move events alone made it feel like it did nothing.
            _dragScrollTimer = new System.Windows.Forms.Timer { Interval = 30 };
            _dragScrollTimer.Tick += (s, e) => DragScrollTick();
            Disposed += (s, e) => { try { _dragScrollTimer.Stop(); _dragScrollTimer.Dispose(); } catch { } };
            Deactivate += (s, e) => FinishDrag();

            var add = new Button { Text = "＋ 添加动作", Left = 20, Top = 586, Width = 125, Height = 32 };
            add.Click += (s, e) => AddActionRow(new HotkeyAction());
            Controls.Add(add);

            _status = new Label
            {
                Left = 145,
                Top = 592,
                Width = 300,
                AutoSize = false,
                Height = 20,
                ForeColor = Color.FromArgb(220, 38, 38)
            };
            Controls.Add(_status);

            var ok = new Button { Text = "保存", Left = 520, Top = 586, Width = 80, Height = 32, DialogResult = DialogResult.None };
            ok.Click += (s, e) => Save();
            Controls.Add(ok);

            var cancel = new Button { Text = "取消", Left = 610, Top = 586, Width = 80, Height = 32, DialogResult = DialogResult.Cancel };
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;

            var actions = _editing.Actions != null && _editing.Actions.Count > 0
                ? _editing.Actions
                : new List<HotkeyAction> { new HotkeyAction() };
            foreach (var action in actions)
                AddActionRow(new HotkeyAction(action.Type, action.Arg));
            _status.ForeColor = Theme.Danger;
            Theme.Apply(this);
            _status.ForeColor = Theme.Danger;

            if (_editing.Protected)
            {
                _label.ReadOnly = true;
                _enabled.Enabled = false;
                _enabled.Checked = true;
                _enabled.Text = "固定启用";
                _actions.Enabled = false;
                add.Enabled = false;
            }
        }

        private void AddActionRow(HotkeyAction action)
        {
            var card = new Panel
            {
                Width = 600,
                Height = 110,
                BackColor = Color.FromArgb(248, 250, 252),
                BorderStyle = BorderStyle.FixedSingle
            };

            var grip = new Label
            {
                Text = "≡",
                Left = 6,
                Top = 8,
                Width = 24,
                Height = 36,
                TextAlign = ContentAlignment.MiddleCenter,
                Cursor = Cursors.SizeAll,
                ForeColor = Color.FromArgb(148, 163, 184),
                Font = new Font("Microsoft YaHei UI", 12F)
            };
            card.Controls.Add(grip);

            var seq = new Label
            {
                Name = "seq",
                Text = (_actionCards.Count + 1).ToString(),
                Left = 4,
                Top = 52,
                Width = 26,
                Height = 22,
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Theme.Accent,
                Font = new Font("Microsoft YaHei UI", 8F, FontStyle.Bold)
            };
            card.Controls.Add(seq);

            var type = new ComboBox
            {
                Left = 34,
                Top = 10,
                Width = 154,
                Height = 28,
                DropDownStyle = ComboBoxStyle.DropDownList
            };
            type.Items.AddRange(ActionCatalog.TypeLabels);
            int index = Array.IndexOf(ActionCatalog.TypeKeys, action.Type ?? "key");
            type.SelectedIndex = index < 0 ? 0 : index;
            card.Controls.Add(type);

            var command = new ComboBox
            {
                Left = 198,
                Top = 10,
                Width = 340,
                DropDownStyle = ComboBoxStyle.DropDownList,
                Visible = false
            };
            card.Controls.Add(command);

            var arg = new TextBox { Left = 198, Top = 10, Width = 340, Text = action.Arg ?? "" };
            card.Controls.Add(arg);

            var remove = new Button { Left = 530, Top = 8, Width = 62, Height = 32, Text = "删除" };
            remove.Click += (s, e) =>
            {
                _actionCards.Remove(card);
                _actions.Controls.Remove(card);
                card.Dispose();
                RelayoutActionCards();
            };
            card.Controls.Add(remove);

            var hint = new Label
            {
                Name = "hint",
                Left = 34,
                Top = 52,
                Width = 510,
                Height = 34,
                ForeColor = Color.FromArgb(107, 114, 128),
                Text = ActionCatalog.HintFor(action.Type ?? "key"),
                Font = new Font("Microsoft YaHei UI", 8F)
            };
            card.Controls.Add(hint);

            MouseEventHandler startDrag = (s, e) =>
            {
                if (e.Button != MouseButtons.Left || _dragCard != null) return;
                _dragCard = card;
                _dragStart = _actions.PointToClient(Cursor.Position);
                int scroll = ScrollY();
                _dragStartContentY = _dragStart.Y + scroll;
                _dragOriginalContentTop = card.Top + scroll;
                _insertIndex = _actionCards.IndexOf(card);
                _dragging = false;
                card.Capture = true;
                card.BringToFront();
                _dragScrollTimer.Start();
            };
            MouseEventHandler moveDrag = (s, e) =>
            {
                if (_dragCard != card || e.Button != MouseButtons.Left) return;
                Point p = _actions.PointToClient(Cursor.Position);
                if (!_dragging && Math.Abs(p.Y - _dragStart.Y) < 6) return;
                _dragging = true;
                UpdateDragFromCursor(p);
            };
            MouseEventHandler endDrag = (s, e) =>
            {
                if (_dragCard != card) return;
                FinishDrag();
            };
            card.MouseDown += startDrag;
            card.MouseMove += moveDrag;
            card.MouseUp += endDrag;
            // If the mouse capture is stolen (Alt+Tab, another window), finish the
            // drag instead of leaving the scroll timer running forever.
            card.MouseCaptureChanged += (s, e) =>
            {
                if (_dragCard == card && !card.Capture) FinishDrag();
            };
            grip.MouseDown += startDrag;
            grip.MouseMove += moveDrag;
            grip.MouseUp += endDrag;
            hint.MouseDown += startDrag;
            hint.MouseMove += moveDrag;
            hint.MouseUp += endDrag;

            string lastType = action.Type ?? "key";
            Action refresh = () =>
            {
                if (type.SelectedIndex < 0) return;
                string key = ActionCatalog.TypeKeys[type.SelectedIndex];
                if (!string.Equals(lastType, key, StringComparison.Ordinal))
                {
                    arg.Text = "";
                    lastType = key;
                }
                bool system = key == "system";
                bool window = key == "window";
                bool toggle = key == "toggle_hotkey";
                bool enableTarget = key == "enable_hotkey" || key == "disable_hotkey";
                bool commandType = system || window || toggle || enableTarget;
                command.Visible = commandType;
                if (toggle || enableTarget)
                {
                    if (command.Tag as string != key)
                    {
                        command.Items.Clear();
                        if (enableTarget) command.Items.Add("全部快捷键");
                        foreach (var item in _allHotkeys.Where(x => x != null))
                            command.Items.Add(item.Label);
                        command.Tag = key;
                        int selected = 0;
                        if (!(enableTarget && string.Equals(action.Arg, "__all__", StringComparison.OrdinalIgnoreCase)))
                        {
                            for (int i = 0; i < _allHotkeys.Count; i++)
                            {
                                if (string.Equals(_allHotkeys[i].Id, action.Arg, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(_allHotkeys[i].Label, action.Arg, StringComparison.OrdinalIgnoreCase))
                                {
                                    selected = i + (enableTarget ? 1 : 0);
                                    break;
                                }
                            }
                        }
                        if (command.Items.Count > 0) command.SelectedIndex = selected;
                    }
                    arg.Visible = false;
                    command.Left = 198;
                    command.Width = 332;
                }
                else if (commandType)
                {
                    string[] labels = system ? ActionCatalog.SystemLabels : ActionCatalog.WindowLabels;
                    string[] values = system ? ActionCatalog.SystemValues : ActionCatalog.WindowValues;
                    if (command.Items.Count != labels.Length || command.Tag as string != key)
                    {
                        command.Items.Clear();
                        command.Items.AddRange(labels);
                        command.Tag = key;
                        int selected = string.IsNullOrEmpty(action.Arg) ? 0 : values.Length - 1;
                        for (int i = 0; i < values.Length; i++)
                        {
                            if (values[i] == (action.Arg ?? "")) { selected = i; break; }
                        }
                        command.SelectedIndex = selected;
                    }
                    bool custom = command.SelectedIndex == values.Length - 1;
                    arg.Visible = custom;
                    arg.ReadOnly = custom;
                    arg.Cursor = custom ? Cursors.Hand : Cursors.IBeam;
                    command.Left = 198;
                    command.Width = 156;
                    arg.Left = 360;
                    arg.Width = 170;
                }
                else
                {
                    arg.Visible = true;
                    arg.ReadOnly = false;
                    arg.Cursor = Cursors.IBeam;
                    arg.Left = 198;
                    arg.Width = 332;
                }
                hint.Text = ActionCatalog.HintFor(key);
            };

            type.SelectedIndexChanged += (s, e) => refresh();
            command.SelectedIndexChanged += (s, e) =>
            {
                if (command.Tag as string == "system" || command.Tag as string == "window") refresh();
            };
            arg.Click += (s, e) =>
            {
                if (!arg.ReadOnly || !command.Visible) return;
                string title = command.Tag as string == "system" ? "编辑自定义系统命令" : "编辑自定义窗口命令";
                string value = PromptMultiline(title, arg.Text);
                if (value != null) arg.Text = value;
            };
            refresh();

            _actionCards.Add(card);
            _actions.Controls.Add(card);
            RelayoutActionCards();
        }

        private sealed class BufferedPanel : Panel
        {
            public BufferedPanel()
            {
                DoubleBuffered = true;
            }
        }

        private int ScrollY()
        {
            return -_actions.AutoScrollPosition.Y;
        }

        private int ActionCardWidth()
        {
            return Math.Max(420, Math.Min(600, _actions.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 20));
        }

        private static void SetCardNumber(Panel card, int number)
        {
            var seq = card.Controls.OfType<Label>().FirstOrDefault(x => x.Name == "seq");
            if (seq != null) seq.Text = number.ToString();
        }

        /// <summary>Commits the current drag (or cancels it if nothing moved) and resets state.</summary>
        private void FinishDrag()
        {
            if (_dragCard == null) return;
            var card = _dragCard;
            _dragScrollTimer.Stop();
            card.Capture = false;
            bool moved = _dragging;
            int at = _insertIndex;
            _dragCard = null;
            _dragging = false;
            _insertIndex = -1;
            if (moved && at >= 0)
            {
                _actionCards.Remove(card);
                at = Math.Max(0, Math.Min(at, _actionCards.Count));
                _actionCards.Insert(at, card);
            }
            int keepScroll = ScrollY();
            RelayoutActionCards();
            _actions.PerformLayout();
            _actions.BeginInvoke(new Action(() =>
            {
                int max = Math.Max(0, _actions.AutoScrollMinSize.Height - _actions.ClientSize.Height);
                _actions.AutoScrollPosition = new Point(0, Math.Min(keepScroll, max));
                _actions.Invalidate();
            }));
            _actions.Invalidate();
        }

        private int ComputeInsertIndex(int draggedCenter)
        {
            // Compare the dragged card's centre against the compacted slot
            // centres of the other cards. This is stable at drag start and does
            // not depend on the current scroll position.
            int index = 0;
            int compacted = 0;
            foreach (var c in _actionCards)
            {
                if (c == _dragCard) continue;
                int center = 8 + compacted * 118 + 55;
                if (draggedCenter > center) index++;
                compacted++;
            }
            return index;
        }

        /// <summary>Positions the dragged card for the given cursor position (viewport coords).</summary>
        private void UpdateDragFromCursor(Point p)
        {
            if (_dragCard == null) return;
            int scroll = ScrollY();
            int contentY = p.Y + scroll;
            int delta = contentY - _dragStartContentY;
            int maxTop = 8 + Math.Max(0, _actionCards.Count - 1) * 118;
            int contentTop = Math.Max(8, Math.Min(maxTop, _dragOriginalContentTop + delta));
            _dragCard.Top = contentTop - scroll;

            int center = contentTop + _dragCard.Height / 2;
            int insert = ComputeInsertIndex(center);
            if (insert != _insertIndex)
            {
                _insertIndex = insert;
                ReflowActionCardsWithGap(insert);
            }
            _actions.Invalidate();
        }

        /// <summary>Scrolls continuously while the pointer is held near the panel edge.</summary>
        private void DragScrollTick()
        {
            if (!_dragging || _dragCard == null) return;
            Point p = _actions.PointToClient(Cursor.Position);
            int edge = 28;
            int dir = p.Y < edge ? -1 : (p.Y > _actions.ClientSize.Height - edge ? 1 : 0);
            if (dir != 0)
            {
                int scroll = ScrollY();
                int maxScroll = Math.Max(0, _actions.AutoScrollMinSize.Height - _actions.ClientSize.Height);
                int target = Math.Max(0, Math.Min(maxScroll, scroll + dir * 8));
                if (target != scroll)
                {
                    _actions.AutoScrollPosition = new Point(0, target);
                    p = _actions.PointToClient(Cursor.Position);
                }
            }
            UpdateDragFromCursor(p);
        }

        /// <summary>While dragging, close the original hole and leave a gap at the drop position.
        /// Never touches AutoScrollMinSize: changing it while scrolled makes the
        /// panel jump back to the top.</summary>
        private void ReflowActionCardsWithGap(int insertIndex)
        {
            if (_actions == null) return;
            int width = ActionCardWidth();
            int scroll = ScrollY();
            _actions.SuspendLayout();
            try
            {
                int compacted = 0;
                foreach (var c in _actionCards)
                {
                    if (c == _dragCard) continue;
                    int slot = compacted < insertIndex ? compacted : compacted + 1;
                    c.SetBounds(8, 8 + slot * 118 - scroll, width, 110);
                    SetCardNumber(c, slot + 1);
                    compacted++;
                }
                if (_dragCard != null) SetCardNumber(_dragCard, insertIndex + 1);
            }
            finally
            {
                _actions.ResumeLayout(false);
            }
        }

        private void RelayoutActionCards()
        {
            if (_actions == null) return;
            int width = ActionCardWidth();
            int top = 8;
            int number = 0;
            int scroll = ScrollY();
            foreach (var card in _actionCards)
            {
                card.SetBounds(8, top - scroll, width, 110);
                SetCardNumber(card, ++number);
                var remove = card.Controls.OfType<Button>().FirstOrDefault();
                int right = width - 8;
                if (remove != null)
                {
                    remove.Left = right - remove.Width;
                    right = remove.Left - 8;
                }
                var command = card.Controls.OfType<ComboBox>().Skip(1).FirstOrDefault();
                var arg = card.Controls.OfType<TextBox>().FirstOrDefault();
                if (command != null) command.Width = Math.Max(100, right - command.Left);
                if (arg != null)
                {
                    arg.Width = Math.Max(80, right - arg.Left);
                    if (command != null && command.Visible && arg.Visible)
                    {
                        command.Width = Math.Min(156, Math.Max(100, right - command.Left));
                        arg.Left = command.Left + command.Width + 6;
                        arg.Width = Math.Max(80, right - arg.Left);
                    }
                }
                var hint = card.Controls.OfType<Label>().FirstOrDefault(x => x.Name == "hint");
                if (hint != null) hint.Width = Math.Max(100, right - 34);
                top += 118;
            }
            _actions.AutoScrollMinSize = new Size(0, top + 4);
        }

        private static string PromptMultiline(string title, string current)
        {
            using (var form = new Form
            {
                Text = title,
                Width = 560,
                Height = 300,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = Theme.Surface,
                ForeColor = Theme.Text,
                Font = new Font("Microsoft YaHei UI", 9F)
            })
            {
                var box = new TextBox
                {
                    Multiline = true,
                    AcceptsReturn = true,
                    ScrollBars = ScrollBars.Vertical,
                    Dock = DockStyle.Fill,
                    Text = current ?? "",
                    Font = new Font("Consolas", 10F)
                };
                var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 14, 14, 10) };
                body.Controls.Add(box);
                var bottom = new Panel { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(14, 8, 14, 8) };
                var ok = new Button { Text = "保存", Dock = DockStyle.Right, Width = 86, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "取消", Dock = DockStyle.Right, Width = 86, DialogResult = DialogResult.Cancel };
                bottom.Controls.Add(cancel);
                bottom.Controls.Add(ok);
                form.Controls.Add(body);
                form.Controls.Add(bottom);
                form.AcceptButton = ok;
                form.CancelButton = cancel;
                Theme.Apply(form);
                return form.ShowDialog() == DialogResult.OK ? box.Text : null;
            }
        }

        private void Save()
        {
            _status.Text = "";
            string label = _label.Text.Trim();
            if (label.Length == 0)
            {
                _status.Text = "请填写名称";
                return;
            }
            uint mods, key;
            string error;
            if (string.Equals(_combo.Text.Trim(), "ctrl+alt+", StringComparison.OrdinalIgnoreCase))
            {
                _status.Text = "请补全快捷键，例如 ctrl+alt+1";
                _combo.Focus();
                return;
            }
            if (!HotkeyParser.TryParse(_combo.Text, out mods, out key, out error))
            {
                _status.Text = error;
                return;
            }
            var list = new List<HotkeyAction>();
            if (_editing.Protected)
            {
                if (_editing.Actions != null)
                    foreach (var action in _editing.Actions)
                        if (action != null) list.Add(new HotkeyAction(action.Type, action.Arg));
            }
            else
            {
            foreach (var control in _actionCards.OrderBy(c => c.Top))
            {
                var combos = control.Controls.OfType<ComboBox>().ToList();
                var type = combos.FirstOrDefault();
                var command = combos.Count > 1 ? combos[1] : null;
                var arg = control.Controls.OfType<TextBox>().FirstOrDefault();
                if (type == null || type.SelectedIndex < 0) continue;
                string typeKey = ActionCatalog.TypeKeys[type.SelectedIndex];
                string argValue;
                if (typeKey == "toggle_hotkey" || typeKey == "enable_hotkey" || typeKey == "disable_hotkey")
                {
                    string selectedLabel = command == null ? null : command.SelectedItem as string;
                    if (typeKey != "toggle_hotkey" && string.Equals(selectedLabel, "全部快捷键", StringComparison.Ordinal))
                    {
                        argValue = "__all__";
                    }
                    else
                    {
                        var target = _allHotkeys.FirstOrDefault(h => h != null &&
                            string.Equals(h.Label, selectedLabel, StringComparison.OrdinalIgnoreCase));
                        if (target == null)
                        {
                            _status.Text = "请选择目标快捷键";
                            return;
                        }
                        argValue = target.Id;
                    }
                }
                else if (typeKey == "system" || typeKey == "window")
                {
                    if (command == null || command.SelectedIndex < 0)
                    {
                        _status.Text = "请选择命令";
                        return;
                    }
                    string[] values = typeKey == "system" ? ActionCatalog.SystemValues : ActionCatalog.WindowValues;
                    argValue = values[command.SelectedIndex];
                    if (argValue == "__custom__")
                        argValue = arg == null ? "" : arg.Text.Trim();
                }
                else
                {
                    argValue = arg == null ? "" : arg.Text.Trim();
                }
                if (argValue.Length == 0)
                {
                    _status.Text = "请填写/选择 “" + ActionCatalog.LabelFor(typeKey) + "” 的参数";
                    return;
                }
                list.Add(new HotkeyAction(typeKey, argValue));
            }
            }
            if (list.Count == 0)
            {
                _status.Text = "至少添加一个动作";
                return;
            }
            var result = new HotkeyBinding
            {
                Id = string.IsNullOrWhiteSpace(_editing.Id) ? Guid.NewGuid().ToString("N") : _editing.Id,
                Label = _editing.Protected ? _editing.Label : label,
                Combo = HotkeyParser.Format(mods, key),
                Enabled = _editing.Protected ? true : _enabled.Checked,
                Protected = _editing.Protected,
                Actions = list
            };
            var cycle = HotkeyGraph.FindCycle(result, _allHotkeys);
            if (cycle != null)
            {
                if (MessageBox.Show(this,
                    "检测到快捷键循环：\n" + HotkeyGraph.Describe(cycle) +
                    "\n\nA 触发 B、B 又触发 A（包括 A→B→C→…→A）会反复执行，可能拖慢甚至卡死电脑。\n仍要保存吗？",
                    "严重：检测到快捷键循环", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    _status.Text = "存在快捷键循环，未保存";
                    return;
                }
            }
            if (Validator != null)
            {
                string validation = Validator(result);
                if (!string.IsNullOrEmpty(validation))
                {
                    _status.Text = validation;
                    return;
                }
            }
            Result = result;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
