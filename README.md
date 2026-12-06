# AUREON FM

<img width="1276" height="977" alt="Знімок екрана 2026-12-06 143122" src="https://github.com/user-attachments/assets/87bbf3d7-6f4f-4a44-b97b-8ae8f1a6555b" />


**English** | [Українська](https://github.com/CapitanSashko/AUREON-File-Manager/blob/main/Explorer/README.uk.md)

**AUREON FM** is a modern, fast dual-pane file manager for Windows built with C# and WinForms, inspired by classic orthodox file managers (like Far Manager) and adapted to a sleek dark/accented visual style.

---

## ✨ Key Features

### 🗂 Dual-Pane Navigation & Tabs
- **Independent Dual Panes** with quick switching (`Tab`), drive bars with free/used space indicators, and interactive breadcrumb navigation.
- **Multi-Tab Support** per pane with session restoration (`RestoreSession`), middle-click closing, and instant **Quick Jump** (`Ctrl+Q`) across recent folders, bookmarks, drives, and open tabs.
- **Collapsible Folder Tree** (`ThemedTreeView`) with Favorites, Drives, and SFTP connections.

### ⚡ High-Performance Virtual File Lists
- Powered by `ListView` in `VirtualMode` with custom owner-drawn rendering (`ThemedViews`) for instant loading of large directories.
- **Smart Date Grouping & Freshness Indicators**: Collapsible chronological sections (*Today*, *Yesterday*, *Earlier this week*, *Last week*, *Earlier this month*, *Earlier this year*, *Older*) with relative timestamps and accent color highlighting.
- Native shell icons extraction for files, folders, `.exe`, `.ico`, and `.lnk` shortcuts.
- Instant live filtering per pane and multi-criteria sorting.

### 📦 Archives & Remote SFTP
- **Virtual File System (VFS)**: Browse and extract `.zip` and other supported archives seamlessly as regular folders, or pack selected items (`Alt+F5` / `Alt+F9`).
- **Built-in SFTP Client & SSH Terminal**:
  - Manage remote files side-by-side with local directories, view POSIX permissions/owners, and automatically re-upload edited remote files.
  - Integrated SSH terminal with scrollback history, multi-line paste protection, and font zooming (`Ctrl + Mouse Wheel`).

### 🛠 Built-in Viewer, Editor & Tools
- **File Viewer (`F3`)**: Fast text and Hex mode (`F4`), encoding switcher (`F8`), progressive chunk loading (`F6`), and text search (`Ctrl+F`).
- **Code & Text Editor (`F4`)**: Multi-tab editor with syntax highlighting, bracket auto-closing, whitespace visualization, line wrapping, and automatic `.bak` backups on remote servers.
- **Batch Rename (`Alt+F6`)** and **Directory Synchronization**.
- **Background Transfer Queue**: Non-blocking copy/move/delete operations with live speed graphs, ETA estimation, pause/resume, automatic resume on failure, and themed conflict resolution dialogs.

### 🎨 Themes & Customization
- **4 Built-in Themes**: **AUREON** (deep midnight blue with neon cyan accent), **Dark**, **Light**, and **System** (follows Windows theme).
- **Custom Accent Colors**: Choose from curated presets or pick any custom color.
- **Fully Rebindable Hotkeys**: Customize shortcuts via *Settings → Hotkeys* (`Ctrl+,`).

---

## ⌨️ Default Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `F1` | Help & Hotkeys reference |
| `F2` | Rename item |
| `F3` | View file (Text / Hex) |
| `F4` | Edit file (`Shift+F4` — New file) |
| `F5` | Copy (`Alt+F5` — Pack to ZIP) |
| `F6` | Move (`Shift+F6` — Rename, `Alt+F6` — Batch rename) |
| `F7` | Create folder (`Alt+F7` — Search files) |
| `F8` | Delete (`Shift+F8` — Permanent delete) |
| `F9` | Open Terminal (`Alt+F9` — Extract archive) |
| `F10` | Exit |
| `Ctrl+Q` | Quick Jump (Recent, Bookmarks, Drives) |
| `Ctrl+,` | Open Settings |
| ``Ctrl+` `` | Toggle SSH Terminal panel |
| `Insert` | Mark / unmark item |

---

## 🚀 Building & Running

### Requirements
- **Windows 10 (1903+) / Windows 11** (for DWM dark title bars and rounded window corners)
- **.NET 8.0 SDK** (or compatible .NET Windows Desktop Runtime)

### Build from Source
```bash
git clone https://github.com/your-username/AureonFM.git
cd AureonFM
dotnet build -c Release
```

---

## 📁 Configuration & Data
User settings, session tabs, bookmarks, and saved SFTP connection profiles are stored in:
```text
%AppData%\AureonFM\settings.json
```
*(Passwords and passphrases are encrypted and bound to the current Windows user account).*
