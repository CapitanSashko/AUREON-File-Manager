namespace Explorer
{
    partial class Form1
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
                components.Dispose();
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        private void InitializeComponent()
        {
            System.ComponentModel.ComponentResourceManager resources =
                new System.ComponentModel.ComponentResourceManager(typeof(Form1));

            menuStrip1 = new MenuStrip();
            файлMenu = new ToolStripMenuItem();
            copyMenu = new ToolStripMenuItem();
            moveMenu = new ToolStripMenuItem();
            deleteMenu = new ToolStripMenuItem();
            createMenu = new ToolStripMenuItem();
            folderMenu = new ToolStripMenuItem();
            favoritesMenu = new ToolStripMenuItem();
            addFavoriteMenu = new ToolStripMenuItem();
            viewMenu = new ToolStripMenuItem();
            togglePreviewMenu = new ToolStripMenuItem();
            toggleTreeMenu = new ToolStripMenuItem();
            toggleHiddenMenu = new ToolStripMenuItem();

            toolStrip1 = new ToolStrip();
            btnTreeToggle = new ToolStripButton();
            btnView = new ToolStripButton();
            btnEdit = new ToolStripButton();
            btnCopy = new ToolStripButton();
            btnMove = new ToolStripButton();
            btnNewFolder = new ToolStripButton();
            btnDelete = new ToolStripButton();
            toolStripSeparator1 = new ToolStripSeparator();
            btnTogglePreview = new ToolStripButton();
            btnNewTab = new ToolStripButton();
            btnCloseTab = new ToolStripButton();
            btnRefresh = new ToolStripButton();

            splitMain = new SplitContainer();
            panelLeft = new Panel();
            tabControlLeft = new ThemedTabControl();
            tabPageLeft = new TabPage();
            listViewLeft = new ListView();
            filterLeft = new TextBox();
            pathBoxLeft = new TextBox();
            panelRight = new Panel();
            tabControlRight = new ThemedTabControl();
            tabPageRight = new TabPage();
            listViewRight = new ListView();
            filterRight = new TextBox();
            pathBoxRight = new TextBox();
            panelPreview = new Panel();
            previewHeader = new Label();
            previewContent = new Panel();
            panelTree = new Panel();
            treeView = new ThemedTreeView();

            statusStrip1 = new StatusStrip();
            statusLabel = new ToolStripStatusLabel();
            progressBar = new ToolStripProgressBar();

            menuStrip1.SuspendLayout();
            toolStrip1.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)splitMain).BeginInit();
            splitMain.Panel1.SuspendLayout();
            splitMain.Panel2.SuspendLayout();
            splitMain.SuspendLayout();
            panelLeft.SuspendLayout();
            tabControlLeft.SuspendLayout();
            tabPageLeft.SuspendLayout();
            panelRight.SuspendLayout();
            tabControlRight.SuspendLayout();
            tabPageRight.SuspendLayout();
            panelPreview.SuspendLayout();
            panelTree.SuspendLayout();
            statusStrip1.SuspendLayout();
            SuspendLayout();

            // ===== menuStrip1 =====
            menuStrip1.BackColor = Color.FromArgb(250, 250, 250);
            menuStrip1.Font = new Font("Segoe UI", 9.5F);
            menuStrip1.Items.AddRange(new ToolStripItem[] { файлMenu, createMenu, favoritesMenu, viewMenu });
            menuStrip1.Location = new Point(0, 0);
            menuStrip1.Name = "menuStrip1";
            menuStrip1.Size = new Size(1300, 27);
            menuStrip1.TabIndex = 0;

            файлMenu.DropDownItems.AddRange(new ToolStripItem[] { copyMenu, moveMenu, deleteMenu });
            файлMenu.Name = "файлMenu";
            файлMenu.Text = "Файл";

            copyMenu.Name = "copyMenu";
            copyMenu.ShortcutKeys = Keys.F5;
            copyMenu.Text = "Копіювати (F5)";
            copyMenu.Click += (s, e) => _ = CopySelectedAsync();

            moveMenu.Name = "moveMenu";
            moveMenu.ShortcutKeys = Keys.F6;
            moveMenu.Text = "Перемістити (F6)";
            moveMenu.Click += (s, e) => _ = MoveSelectedAsync();

            deleteMenu.Name = "deleteMenu";
            deleteMenu.ShortcutKeys = Keys.F8;
            deleteMenu.Text = "Видалити у кошик (F8)";
            deleteMenu.Click += (s, e) => _ = DeleteSelectedAsync();

            createMenu.DropDownItems.AddRange(new ToolStripItem[] { folderMenu });
            createMenu.Name = "createMenu";
            createMenu.Text = "Створити";

            folderMenu.Name = "folderMenu";
            folderMenu.ShortcutKeys = Keys.F7;
            folderMenu.Text = "Папку (F7)";
            folderMenu.Click += (s, e) => CreateFolder();

            favoritesMenu.DropDownItems.AddRange(new ToolStripItem[] { addFavoriteMenu });
            favoritesMenu.Name = "favoritesMenu";
            favoritesMenu.Text = "Обране";

            addFavoriteMenu.Name = "addFavoriteMenu";
            addFavoriteMenu.ShortcutKeys = Keys.Control | Keys.D;
            addFavoriteMenu.Text = "Додати поточну папку (Ctrl+D)";
            addFavoriteMenu.Click += (s, e) => AddFavorite();

            viewMenu.DropDownItems.AddRange(new ToolStripItem[]
            {
                togglePreviewMenu, toggleTreeMenu, toggleHiddenMenu
            });
            viewMenu.Name = "viewMenu";
            viewMenu.Text = "Вигляд";

            togglePreviewMenu.Name = "togglePreviewMenu";
            togglePreviewMenu.ShortcutKeys = Keys.Control | Keys.P;
            togglePreviewMenu.Text = "Панель перегляду (Ctrl+P)";
            togglePreviewMenu.Click += (s, e) => TogglePreview();

            toggleTreeMenu.Name = "toggleTreeMenu";
            toggleTreeMenu.ShortcutKeys = Keys.Alt | Keys.Shift | Keys.Left;
            toggleTreeMenu.Text = "Дерево (Alt+Shift+←)";
            toggleTreeMenu.Click += (s, e) => ToggleTree();

            toggleHiddenMenu.Name = "toggleHiddenMenu";
            toggleHiddenMenu.ShortcutKeys = Keys.Control | Keys.H;
            toggleHiddenMenu.Text = "Показати приховані (Ctrl+H)";
            toggleHiddenMenu.Click += (s, e) => ToggleHidden();

            // ===== toolStrip1 =====
            toolStrip1.BackColor = Color.FromArgb(245, 246, 248);
            toolStrip1.GripStyle = ToolStripGripStyle.Hidden;
            toolStrip1.Items.AddRange(new ToolStripItem[]
            {
                btnTreeToggle, btnView, btnEdit, btnCopy, btnMove, btnNewFolder, btnDelete,
                toolStripSeparator1, btnTogglePreview, btnNewTab, btnCloseTab, btnRefresh
            });
            toolStrip1.Location = new Point(0, 27);
            toolStrip1.Name = "toolStrip1";
            toolStrip1.Padding = new Padding(8, 3, 8, 3);
            toolStrip1.Size = new Size(1300, 30);
            toolStrip1.TabIndex = 1;

            btnTreeToggle.Text = "Дерево";
            btnTreeToggle.ToolTipText = "Показати/сховати дерево (Alt+Shift+←)";
            btnTreeToggle.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnTreeToggle.Click += (s, e) => ToggleTree();

            btnView.Text = "F3";
            btnView.ToolTipText = "Перегляд (F3)";
            btnView.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnView.Click += (s, e) => ViewSelected();

            btnEdit.Text = "F4";
            btnEdit.ToolTipText = "Редагування (F4)";
            btnEdit.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnEdit.Click += (s, e) => EditSelected();

            btnCopy.Text = "F5";
            btnCopy.ToolTipText = "Копіювати в іншу панель (F5)";
            btnCopy.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnCopy.Click += (s, e) => _ = CopySelectedAsync();

            btnMove.Text = "F6";
            btnMove.ToolTipText = "Перемістити в іншу панель (F6)";
            btnMove.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnMove.Click += (s, e) => _ = MoveSelectedAsync();

            btnNewFolder.Text = "F7";
            btnNewFolder.ToolTipText = "Створити папку (F7)";
            btnNewFolder.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnNewFolder.Click += (s, e) => CreateFolder();

            btnDelete.Text = "F8";
            btnDelete.ToolTipText = "Видалити у кошик (F8)";
            btnDelete.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnDelete.Click += (s, e) => _ = DeleteSelectedAsync();

            btnTogglePreview.Text = "Перегляд";
            btnTogglePreview.ToolTipText = "Панель перегляду (Ctrl+P)";
            btnTogglePreview.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnTogglePreview.Click += (s, e) => TogglePreview();

            btnNewTab.Text = "Нова вкладка";
            btnNewTab.ToolTipText = "Нова вкладка (Ctrl+T)";
            btnNewTab.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnNewTab.Click += (s, e) => NewTab(active);

            btnCloseTab.Text = "Закрити вкладку";
            btnCloseTab.ToolTipText = "Закрити вкладку (Ctrl+W)";
            btnCloseTab.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnCloseTab.Click += (s, e) => CloseCurrentTab(active);

            btnRefresh.Text = "Оновити";
            btnRefresh.ToolTipText = "Оновити (Ctrl+R)";
            btnRefresh.DisplayStyle = ToolStripItemDisplayStyle.Text;
            btnRefresh.Click += (s, e) => { RefreshBoth(); RefreshDrives(); };

            // ===== splitMain =====
            splitMain.BackColor = Color.FromArgb(230, 230, 235);
            splitMain.Dock = DockStyle.Fill;
            splitMain.Location = new Point(0, 57);
            splitMain.Name = "splitMain";
            splitMain.Size = new Size(1300, 489);
            splitMain.SplitterDistance = 480;
            splitMain.SplitterWidth = 3;
            splitMain.TabIndex = 2;

            // panelLeft — с TabControl
            panelLeft.BackColor = Color.FromArgb(248, 249, 250);
            panelLeft.Controls.Add(tabControlLeft);
            panelLeft.Dock = DockStyle.Fill;
            panelLeft.Name = "panelLeft";
            panelLeft.Padding = new Padding(0);

            tabControlLeft.Dock = DockStyle.Fill;
            tabControlLeft.Name = "tabControlLeft";
            tabControlLeft.SelectedIndexChanged += (s, e) => OnTabChanged(left);
            tabControlLeft.Controls.Add(tabPageLeft);

            tabPageLeft.Text = "Нова";
            tabPageLeft.UseVisualStyleBackColor = true;
            tabPageLeft.Controls.Add(listViewLeft);
            tabPageLeft.Controls.Add(filterLeft);
            tabPageLeft.Controls.Add(pathBoxLeft);

            pathBoxLeft.Dock = DockStyle.Top;
            pathBoxLeft.Font = new Font("Segoe UI", 9.5F);
            pathBoxLeft.BackColor = Color.White;
            pathBoxLeft.BorderStyle = BorderStyle.FixedSingle;
            pathBoxLeft.Name = "pathBoxLeft";
            pathBoxLeft.KeyDown += PathBox_KeyDown;

            filterLeft.Dock = DockStyle.Top;
            filterLeft.Font = new Font("Segoe UI", 9F);
            filterLeft.BackColor = Color.FromArgb(252, 252, 252);
            filterLeft.BorderStyle = BorderStyle.FixedSingle;
            filterLeft.Name = "filterLeft";
            filterLeft.PlaceholderText = "Фільтр (Ctrl+F)…";
            filterLeft.KeyDown += FilterBox_KeyDown;
            filterLeft.TextChanged += Filter_TextChanged;

            listViewLeft.AllowDrop = true;
            listViewLeft.Dock = DockStyle.Fill;
            listViewLeft.View = View.Details;
            listViewLeft.FullRowSelect = true;
            listViewLeft.HideSelection = false;
            listViewLeft.MultiSelect = true;
            listViewLeft.BorderStyle = BorderStyle.None;
            listViewLeft.Font = new Font("Segoe UI", 9.5F);
            listViewLeft.Name = "listViewLeft";
            listViewLeft.Columns.Add("Ім'я", 260);
            listViewLeft.Columns.Add("Дата", 130);
            listViewLeft.Columns.Add("Розмір", 90);
            listViewLeft.DoubleClick += ListView_DoubleClick;
            listViewLeft.KeyDown += ListView_KeyDown;
            listViewLeft.SelectedIndexChanged += ListView_SelectedIndexChanged;
            listViewLeft.ColumnClick += ListView_ColumnClick;
            listViewLeft.ItemDrag += ListView_ItemDrag;
            listViewLeft.DragEnter += ListView_DragEnter;
            listViewLeft.DragDrop += ListView_DragDrop;
            listViewLeft.Enter += (s, e) => SetActive(left);
            listViewLeft.MouseDown += (s, e) => SetActive(left);

            // panelRight — дзеркально
            panelRight.BackColor = Color.FromArgb(248, 249, 250);
            panelRight.Controls.Add(tabControlRight);
            panelRight.Dock = DockStyle.Fill;
            panelRight.Name = "panelRight";
            panelRight.Padding = new Padding(0);

            tabControlRight.Dock = DockStyle.Fill;
            tabControlRight.Name = "tabControlRight";
            tabControlRight.SelectedIndexChanged += (s, e) => OnTabChanged(right);
            tabControlRight.Controls.Add(tabPageRight);

            tabPageRight.Text = "Нова";
            tabPageRight.UseVisualStyleBackColor = true;
            tabPageRight.Controls.Add(listViewRight);
            tabPageRight.Controls.Add(filterRight);
            tabPageRight.Controls.Add(pathBoxRight);

            pathBoxRight.Dock = DockStyle.Top;
            pathBoxRight.Font = new Font("Segoe UI", 9.5F);
            pathBoxRight.BackColor = Color.White;
            pathBoxRight.BorderStyle = BorderStyle.FixedSingle;
            pathBoxRight.Name = "pathBoxRight";
            pathBoxRight.KeyDown += PathBox_KeyDown;

            filterRight.Dock = DockStyle.Top;
            filterRight.Font = new Font("Segoe UI", 9F);
            filterRight.BackColor = Color.FromArgb(252, 252, 252);
            filterRight.BorderStyle = BorderStyle.FixedSingle;
            filterRight.Name = "filterRight";
            filterRight.PlaceholderText = "Фільтр (Ctrl+F)…";
            filterRight.KeyDown += FilterBox_KeyDown;
            filterRight.TextChanged += Filter_TextChanged;

            listViewRight.AllowDrop = true;
            listViewRight.Dock = DockStyle.Fill;
            listViewRight.View = View.Details;
            listViewRight.FullRowSelect = true;
            listViewRight.HideSelection = false;
            listViewRight.MultiSelect = true;
            listViewRight.BorderStyle = BorderStyle.None;
            listViewRight.Font = new Font("Segoe UI", 9.5F);
            listViewRight.Name = "listViewRight";
            listViewRight.Columns.Add("Ім'я", 260);
            listViewRight.Columns.Add("Дата", 130);
            listViewRight.Columns.Add("Розмір", 90);
            listViewRight.DoubleClick += ListView_DoubleClick;
            listViewRight.KeyDown += ListView_KeyDown;
            listViewRight.SelectedIndexChanged += ListView_SelectedIndexChanged;
            listViewRight.ColumnClick += ListView_ColumnClick;
            listViewRight.ItemDrag += ListView_ItemDrag;
            listViewRight.DragEnter += ListView_DragEnter;
            listViewRight.DragDrop += ListView_DragDrop;
            listViewRight.Enter += (s, e) => SetActive(right);
            listViewRight.MouseDown += (s, e) => SetActive(right);

            splitMain.Panel1.Controls.Add(panelLeft);
            splitMain.Panel2.Controls.Add(panelRight);

            // ===== panelPreview =====
            panelPreview.BackColor = Color.White;
            panelPreview.Controls.Add(previewContent);
            panelPreview.Controls.Add(previewHeader);
            panelPreview.Dock = DockStyle.Right;
            panelPreview.Name = "panelPreview";
            panelPreview.Padding = new Padding(1, 0, 0, 0);
            panelPreview.Width = 340;

            previewHeader.Dock = DockStyle.Top;
            previewHeader.Height = 28;
            previewHeader.Text = "Перегляд";
            previewHeader.TextAlign = ContentAlignment.MiddleLeft;
            previewHeader.Padding = new Padding(10, 0, 0, 0);
            previewHeader.Font = new Font("Segoe UI Semibold", 9.5F);
            previewHeader.BackColor = Color.FromArgb(245, 246, 248);

            previewContent.Dock = DockStyle.Fill;
            previewContent.BackColor = Color.White;
            previewContent.Padding = new Padding(8);

            // ===== panelTree =====
            panelTree.BackColor = Color.FromArgb(248, 249, 250);
            panelTree.Dock = DockStyle.Left;
            panelTree.Name = "panelTree";
            panelTree.Padding = new Padding(0, 0, 1, 0);
            panelTree.Width = 260;
            panelTree.Visible = false;

            treeView.Dock = DockStyle.Fill;
            treeView.BorderStyle = BorderStyle.None;
            treeView.Font = new Font("Segoe UI", 9.5F);
            treeView.HideSelection = false;
            treeView.ShowLines = false;
            treeView.ShowRootLines = false;
            treeView.ItemHeight = 26;
            treeView.AfterSelect += TreeView_AfterSelect;
            treeView.BeforeExpand += TreeView_BeforeExpand;
            panelTree.Controls.Add(treeView);

            // ===== statusStrip1 =====
            statusStrip1.BackColor = Color.FromArgb(245, 246, 248);
            statusStrip1.Items.AddRange(new ToolStripItem[] { statusLabel, progressBar });
            statusStrip1.Location = new Point(0, 546);
            statusStrip1.Name = "statusStrip1";
            statusStrip1.Size = new Size(1300, 22);
            statusStrip1.SizingGrip = false;

            statusLabel.Name = "statusLabel";
            statusLabel.Spring = true;
            statusLabel.TextAlign = ContentAlignment.MiddleLeft;
            statusLabel.Text = "Готово";

            progressBar.Name = "progressBar";
            progressBar.Size = new Size(150, 16);
            progressBar.Visible = false;
            progressBar.Style = ProgressBarStyle.Continuous;

            // ===== Form1 =====
            FormBorderStyle = FormBorderStyle.Sizable;
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(1300, 568);
            Controls.Add(panelPreview);
            Controls.Add(splitMain);
            Controls.Add(panelTree);
            Controls.Add(statusStrip1);
            Controls.Add(toolStrip1);
            Controls.Add(menuStrip1);
            Font = new Font("Segoe UI", 9.5F);
            Icon = (Icon)resources.GetObject("$this.Icon");
            KeyPreview = true;
            MainMenuStrip = menuStrip1;
            MinimumSize = new Size(1000, 520);
            Name = "Form1";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "AUREON FM";
            KeyDown += Form1_KeyDown;
            Load += Form1_Load;

            menuStrip1.ResumeLayout(false);
            menuStrip1.PerformLayout();
            toolStrip1.ResumeLayout(false);
            toolStrip1.PerformLayout();
            panelLeft.ResumeLayout(false);
            tabControlLeft.ResumeLayout(false);
            tabPageLeft.ResumeLayout(false);
            tabPageLeft.PerformLayout();
            panelRight.ResumeLayout(false);
            tabControlRight.ResumeLayout(false);
            tabPageRight.ResumeLayout(false);
            tabPageRight.PerformLayout();
            panelPreview.ResumeLayout(false);
            panelTree.ResumeLayout(false);
            splitMain.Panel1.ResumeLayout(false);
            splitMain.Panel2.ResumeLayout(false);
            ((System.ComponentModel.ISupportInitialize)splitMain).EndInit();
            splitMain.ResumeLayout(false);
            statusStrip1.ResumeLayout(false);
            statusStrip1.PerformLayout();
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion

        private MenuStrip menuStrip1;
        private ToolStripMenuItem файлMenu;
        private ToolStripMenuItem copyMenu;
        private ToolStripMenuItem moveMenu;
        private ToolStripMenuItem deleteMenu;
        private ToolStripMenuItem createMenu;
        private ToolStripMenuItem folderMenu;
        private ToolStripMenuItem favoritesMenu;
        private ToolStripMenuItem addFavoriteMenu;
        private ToolStripMenuItem viewMenu;
        private ToolStripMenuItem togglePreviewMenu;
        private ToolStripMenuItem toggleTreeMenu;
        private ToolStripMenuItem toggleHiddenMenu;
        private ToolStrip toolStrip1;
        private ToolStripButton btnTreeToggle;
        private ToolStripButton btnView;
        private ToolStripButton btnEdit;
        private ToolStripButton btnCopy;
        private ToolStripButton btnMove;
        private ToolStripButton btnNewFolder;
        private ToolStripButton btnDelete;
        private ToolStripButton btnTogglePreview;
        private ToolStripButton btnNewTab;
        private ToolStripButton btnCloseTab;
        private ToolStripButton btnRefresh;
        private ToolStripSeparator toolStripSeparator1;
        private SplitContainer splitMain;
        private Panel panelLeft;
        private TabPage tabPageLeft;
        private ListView listViewLeft;
        private TextBox filterLeft;
        private TextBox pathBoxLeft;
        private Panel panelRight;
        private TabPage tabPageRight;
        private ListView listViewRight;
        private TextBox filterRight;
        private TextBox pathBoxRight;
        private Panel panelPreview;
        private Label previewHeader;
        private Panel previewContent;
        private Panel panelTree;
        private ThemedTreeView treeView;
        private StatusStrip statusStrip1;
        private ToolStripStatusLabel statusLabel;
        private ToolStripProgressBar progressBar;
        private ThemedTabControl tabControlLeft;
        private ThemedTabControl tabControlRight;

    }
}