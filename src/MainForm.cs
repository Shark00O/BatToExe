using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BatToExe
{
    internal static class WindowProgram
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm();
            // Dropping a script on BatToExe.exe passes its path as the first argument.
            if (args.Length > 0) form.OpenScript(args[0]);
            Application.Run(form);
        }
    }

    internal sealed class MainForm : Form
    {
        private readonly TextBox script = Field("Script file");
        private readonly TextBox output = Field("Save the exe as");
        private readonly TextBox icon = Field("Icon file");
        private readonly CheckBox administrator = Option("Run as &administrator");
        private readonly CheckBox hidden = Option("&Hide the console window");
        private readonly CheckBox keepOpen = Option("&Keep the window open when the script ends");
        private readonly CheckBox unpackedFolder = Option("&Use the included files as the script's folder (%~dp0)");
        private readonly CheckedListBox files = new CheckedListBox
        {
            Dock = DockStyle.Fill, CheckOnClick = true, IntegralHeight = false, HorizontalScrollbar = true, AccessibleName = "Files to include"
        };
        private readonly TextBox product = Field("Product name");
        private readonly TextBox version = Field("Version");
        private readonly TextBox company = Field("Company or author");
        private readonly TextBox description = Field("Description");
        private readonly TextBox copyright = Field("Copyright");
        private readonly TextBox messages = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window, AccessibleName = "Messages"
        };
        private readonly Button convert = Command("&Convert");
        private readonly Button openFolder = Command("Open &folder");
        private readonly TableLayoutPanel page;
        private string suggestedOutput = "";
        private bool busy;

        internal MainForm()
        {
            Text = "BAT to EXE";
            Font = SystemFonts.MessageBoxFont;
            AutoScaleMode = AutoScaleMode.Font;
            StartPosition = FormStartPosition.CenterScreen;
            AllowDrop = true;
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                if (stream != null) Icon = new Icon(stream);

            page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 3 };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Controls.Add(page);

            AddRow(page, "&Script", script, Browse(ChooseScript));
            AddRow(page, "Save &as", output, Browse(ChooseOutput));

            var tabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(3, 10, 3, 10) };
            tabs.TabPages.Add(OptionsPage());
            tabs.TabPages.Add(FilesPage());
            tabs.TabPages.Add(DetailsPage());
            AddWide(tabs, new RowStyle(SizeType.Percent, 60));
            AddWide(messages, new RowStyle(SizeType.Percent, 40));

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 8, 0, 0) };
            convert.Font = new Font(Font, FontStyle.Bold);
            openFolder.Enabled = false;
            buttons.Controls.Add(convert);
            buttons.Controls.Add(openFolder);
            AddWide(buttons, new RowStyle(SizeType.AutoSize));

            AcceptButton = convert;
            float scale = Font.Height / 15f;
            ClientSize = new Size((int)(640 * scale), (int)(500 * scale));
            MinimumSize = new Size((int)(540 * scale), (int)(460 * scale));
            messages.Text = "Choose a .bat or .cmd file, or drop one on this window.\r\nAnyone who has the exe can read the script inside it, so keep passwords out of it.";

            convert.Click += async (s, e) => await ConvertScript();
            openFolder.Click += (s, e) => Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + (string)openFolder.Tag + "\"");
            hidden.CheckedChanged += (s, e) => { keepOpen.Enabled = !hidden.Checked; if (hidden.Checked) keepOpen.Checked = false; };
            script.Leave += (s, e) => { if (script.Modified) { script.Modified = false; OpenScript(script.Text); } };
            DragEnter += (s, e) => e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            DragDrop += (s, e) => Drop((string[])e.Data.GetData(DataFormats.FileDrop));
        }

        internal void OpenScript(string path)
        {
            path = path.Trim().Trim('"');
            script.Text = path;
            for (int i = files.Items.Count - 1; i >= 0; i--)
                if (!files.GetItemChecked(i)) files.Items.RemoveAt(i);
            if (!File.Exists(path)) return;
            path = Path.GetFullPath(path);
            script.Text = path;
            if (output.Text.Length == 0 || output.Text == suggestedOutput)
                output.Text = suggestedOutput = Path.ChangeExtension(path, ".exe");
            try
            {
                List<string> mentioned = Converter.FindMentionedFiles(path);
                foreach (string file in mentioned)
                    AddFile(new IncludedFile { Source = Path.Combine(Path.GetDirectoryName(path), file), RelativePath = file }, false);
                messages.Text = mentioned.Count == 0
                    ? "Ready to convert."
                    : "The script mentions " + (mentioned.Count == 1 ? "a file" : mentioned.Count + " files") + " beside it: " + string.Join(", ", mentioned.Take(6)) +
                      (mentioned.Count > 6 ? " and more" : "") + ".\r\nKeep " + (mentioned.Count == 1 ? "it" : "them") + " beside the exe, or use the Include files tab to pack " + (mentioned.Count == 1 ? "it" : "them") + " inside.";
            }
            catch (IOException error) { messages.Text = error.Message; }
            catch (UnauthorizedAccessException error) { messages.Text = error.Message; }
        }

        private async Task ConvertScript()
        {
            var options = new ConversionOptions
            {
                Script = script.Text, Output = output.Text, Icon = icon.Text,
                Administrator = administrator.Checked, Hidden = hidden.Checked, KeepOpen = keepOpen.Checked,
                ProductName = product.Text, Version = version.Text, Company = company.Text, Description = description.Text, Copyright = copyright.Text
            };
            foreach (FileItem item in files.CheckedItems) options.Files.Add(item.File);
            options.UnpackedIsScriptFolder = unpackedFolder.Checked && options.Files.Count > 0;

            string target = output.Text.Trim().Trim('"');
            if (target.Length > 0 && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) target += ".exe";
            if (File.Exists(target))
            {
                if (MessageBox.Show(this, Path.GetFileName(target) + " already exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                options.Overwrite = true;
            }

            SetBusy(true);
            messages.Text = "Converting...";
            try
            {
                ConversionResult result = await Task.Run(() => Converter.Convert(options));
                var lines = new List<string> { "Created " + result.Output + " (" + (result.Size + 1023) / 1024 + " KB)" };
                lines.AddRange(result.Warnings.Select(w => "Warning: " + w));
                lines.AddRange(result.Notes);
                messages.Text = string.Join("\r\n", lines);
                openFolder.Tag = result.Output;
                openFolder.Enabled = true;
            }
            catch (ConversionException error) { ShowFailure(error); }
            catch (IOException error) { ShowFailure(error); }
            catch (UnauthorizedAccessException error) { ShowFailure(error); }
            finally
            {
                SetBusy(false);
                convert.Focus();
            }
        }

        private void SetBusy(bool value)
        {
            busy = value;
            UseWaitCursor = value;
            foreach (Control control in page.Controls)
                if (control != messages) control.Enabled = !value;
        }

        private void ShowFailure(Exception error)
        {
            messages.Text = "Not converted. " + error.Message;
            System.Media.SystemSounds.Exclamation.Play();
        }

        private void Drop(string[] paths)
        {
            if (busy) return;
            foreach (string path in paths)
            {
                string extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension == ".bat" || extension == ".cmd") OpenScript(path);
                else if (extension == ".ico" && File.Exists(path)) icon.Text = path;
                else AddPath(path);
            }
        }

        private void AddPath(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    foreach (IncludedFile file in Converter.ExpandFolder(script.Text, path)) AddFile(file, true);
                else if (File.Exists(path))
                    AddFile(new IncludedFile { Source = path, RelativePath = Converter.RelativePathFor(script.Text, path) }, true);
            }
            catch (IOException error) { ShowFailure(error); }
            catch (UnauthorizedAccessException error) { ShowFailure(error); }
        }

        private void AddFile(IncludedFile file, bool include)
        {
            for (int i = 0; i < files.Items.Count; i++)
            {
                if (!((FileItem)files.Items[i]).File.Source.Equals(file.Source, StringComparison.OrdinalIgnoreCase)) continue;
                if (include) files.SetItemChecked(i, true);
                return;
            }
            files.Items.Add(new FileItem { File = file }, include);
        }

        private void ChooseScript(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog { Title = "Choose a script", Filter = "Batch files (*.bat;*.cmd)|*.bat;*.cmd" })
                if (dialog.ShowDialog(this) == DialogResult.OK) OpenScript(dialog.FileName);
        }

        private void ChooseOutput(object sender, EventArgs e)
        {
            // Convert asks before it replaces a file, so this dialog does not ask as well.
            using (var dialog = new SaveFileDialog { Title = "Save the exe as", Filter = "Programs (*.exe)|*.exe", DefaultExt = "exe", OverwritePrompt = false })
            {
                if (output.Text.Length > 0)
                {
                    try
                    {
                        dialog.InitialDirectory = Path.GetDirectoryName(output.Text);
                        dialog.FileName = Path.GetFileName(output.Text);
                    }
                    catch (ArgumentException) { }
                }
                if (dialog.ShowDialog(this) == DialogResult.OK) output.Text = dialog.FileName;
            }
        }

        private void ChooseIcon(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog { Title = "Choose an icon", Filter = "Icons and pictures|*.ico;*.png;*.jpg;*.jpeg;*.bmp;*.gif" })
                if (dialog.ShowDialog(this) == DialogResult.OK) icon.Text = dialog.FileName;
        }

        private TabPage OptionsPage()
        {
            TableLayoutPanel grid = Grid(3);
            AddRow(grid, "&Icon", icon, Browse(ChooseIcon));
            foreach (CheckBox option in new[] { administrator, hidden, keepOpen })
            {
                int row = grid.RowCount++;
                grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                grid.Controls.Add(option, 1, row);
            }
            AddSpace(grid);
            return Page("Options", grid);
        }

        private TabPage FilesPage()
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(8), ColumnCount = 2 };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var hint = new Label { Text = "Ticked files are packed into the exe and unpacked while it runs.", AutoSize = true, Margin = new Padding(3, 3, 3, 6) };
            grid.Controls.Add(hint, 0, 0);
            grid.SetColumnSpan(hint, 2);
            grid.Controls.Add(files, 0, 1);
            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Margin = new Padding(3, 0, 0, 0) };
            Button addFiles = Command("Add fi&les..."), addFolder = Command("Add f&older..."), remove = Command("&Remove");
            addFiles.Click += (s, e) =>
            {
                using (var dialog = new OpenFileDialog { Title = "Add files", Multiselect = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) foreach (string path in dialog.FileNames) AddPath(path);
            };
            addFolder.Click += (s, e) =>
            {
                using (var dialog = new FolderBrowserDialog { Description = "Add every file in a folder", ShowNewFolderButton = false })
                    if (dialog.ShowDialog(this) == DialogResult.OK) AddPath(dialog.SelectedPath);
            };
            remove.Click += (s, e) => { if (files.SelectedIndex >= 0) files.Items.RemoveAt(files.SelectedIndex); };
            buttons.Controls.AddRange(new Control[] { addFiles, addFolder, remove });
            grid.Controls.Add(buttons, 1, 1);
            grid.Controls.Add(unpackedFolder, 0, 2);
            grid.SetColumnSpan(unpackedFolder, 2);
            return Page("Include files", grid);
        }

        private TabPage DetailsPage()
        {
            TableLayoutPanel grid = Grid(2);
            version.Text = "1.0.0";
            AddRow(grid, "Product &name", product, null);
            AddRow(grid, "&Version", version, null);
            AddRow(grid, "Co&mpany or author", company, null);
            AddRow(grid, "&Description", description, null);
            AddRow(grid, "Copyri&ght", copyright, null);
            AddSpace(grid);
            return Page("File details", grid);
        }

        private static TabPage Page(string title, Control content)
        {
            var tab = new TabPage(title) { UseVisualStyleBackColor = true };
            tab.Controls.Add(content);
            return tab;
        }

        private static TableLayoutPanel Grid(int columns)
        {
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(8), ColumnCount = columns };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            if (columns == 3) grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return grid;
        }

        private static void AddRow(TableLayoutPanel grid, string label, Control field, Control button)
        {
            int row = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 10, 3) }, 0, row);
            grid.Controls.Add(field, 1, row);
            if (button != null) grid.Controls.Add(button, 2, row);
        }

        // An empty last row takes the spare height, so the real rows stay evenly spaced.
        private static void AddSpace(TableLayoutPanel grid)
        {
            grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        }

        private void AddWide(Control control, RowStyle style)
        {
            int row = page.RowCount++;
            page.RowStyles.Add(style);
            page.Controls.Add(control, 0, row);
            page.SetColumnSpan(control, 3);
        }

        private static TextBox Field(string name)
        {
            return new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, AccessibleName = name };
        }

        private static CheckBox Option(string text)
        {
            return new CheckBox { Text = text, AutoSize = true, Margin = new Padding(3, 5, 3, 3) };
        }

        private static Button Command(string text)
        {
            return new Button { Text = text, AutoSize = true, MinimumSize = new Size(96, 28), UseVisualStyleBackColor = true };
        }

        private static Button Browse(EventHandler action)
        {
            Button button = Command("Browse...");
            button.Click += action;
            return button;
        }

        private sealed class FileItem
        {
            internal IncludedFile File;
            public override string ToString() { return File.RelativePath; }
        }
    }
}
