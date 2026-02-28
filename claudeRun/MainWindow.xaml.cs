using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;

namespace ClaudeLauncher
    {
    public partial class MainWindow : Window
        {
        private const string ConfigFileName = "launcher_config.json";
        private const string ExeConfigFileName = "exe_config.txt";
        private const string WindowConfigFileName = "window_config.json";

        private List<ProjectItem> _recentProjects = new List<ProjectItem>();
        private IntPtr _terminalHandle = IntPtr.Zero;
        private bool _isDocked = true; // 【新增】吸附状态锁

        // ================= Win32 底层 API 魔法库 =================
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow( IntPtr hWnd );

        [DllImport("user32.dll")]
        private static extern void keybd_event( byte bVk , byte bScan , uint dwFlags , int dwExtraInfo );

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect( IntPtr hWnd , out RECT lpRect );

        [DllImport("user32.dll" , SetLastError = true)]
        private static extern bool SetWindowPos( IntPtr hWnd , IntPtr hWndInsertAfter , int X , int Y , int cx , int cy , uint uFlags );

        [DllImport("user32.dll" , CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage( IntPtr hWnd , uint Msg , IntPtr wParam , IntPtr lParam );

        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        const int VK_CONTROL = 0x11;
        const int VK_V = 0x56;
        const int VK_RETURN = 0x0D;
        const uint KEYEVENTF_KEYUP = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint WM_CLOSE = 0x0010;
        const int WM_SYSCOMMAND = 0x0112;

        public MainWindow()
            {
            InitializeComponent();
            // 【核心修复】：如果是 Visual Studio 的设计器在渲染界面，直接退出，不要往下执行真实的业务逻辑！
            if( System.ComponentModel.DesignerProperties.GetIsInDesignMode(this) )
                return;
            LoadRecentProjects();
            LoadExePath();
            LoadWindowSettings();

            this.MouseLeftButtonDown += ( s , e ) =>
            {
                if( !( e.OriginalSource is System.Windows.Controls.TextBox ) &&
                    !( e.OriginalSource is System.Windows.Controls.Button ) &&
                    !( e.OriginalSource is System.Windows.Shapes.Rectangle ) )
                    {
                    this.DragMove();
                    }
            };

            CommandTextBox.PreviewKeyDown += ( s , e ) =>
            {
                if( e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control )
                    {
                    e.Handled = true;
                    SendCommand_Click(null , null);
                    }
            };

            this.LocationChanged += SyncTerminalPosition;
            this.SizeChanged += SyncTerminalPosition;
            }

        // ================= 【新增】磁吸开关逻辑 =================
        private void ToggleDock_Click( object sender , RoutedEventArgs e )
            {
            _isDocked = !_isDocked;
            if( _isDocked )
                {
                DockToggleButton.Content = "🔗";
                DockToggleButton.Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#3FA9F5");
                DockToggleButton.ToolTip = "已吸附 (点击解除)";
                SyncTerminalPosition(null , null); // 立即强行吸附回来
                }
            else
                {
                DockToggleButton.Content = "🔓";
                DockToggleButton.Foreground = System.Windows.Media.Brushes.Gray;
                DockToggleButton.ToolTip = "自由移动 (点击吸附)";
                }
            }

        // ================= 窗口状态存取逻辑 =================
        private void LoadWindowSettings()
            {
            if( File.Exists(WindowConfigFileName) )
                {
                try
                    {
                    var ws = JsonSerializer.Deserialize<WindowSettings>(File.ReadAllText(WindowConfigFileName));
                    if( ws != null && ws.Left >= -20 && ws.Top >= -20 && ws.Width >= this.MinWidth && ws.Height >= this.MinHeight )
                        {
                        this.WindowStartupLocation = WindowStartupLocation.Manual;
                        this.Left = ws.Left;
                        this.Top = ws.Top;
                        this.Width = ws.Width;
                        this.Height = ws.Height;
                        }
                    }
                catch { }
                }
            }

        private void SaveWindowSettings()
            {
            try
                {
                var ws = new WindowSettings { Left = this.Left , Top = this.Top , Width = this.Width , Height = this.Height };
                File.WriteAllText(WindowConfigFileName , JsonSerializer.Serialize(ws));
                }
            catch { }
            }

        // ================= 完美四向拉伸机制 =================
        private void Resize_Init( object sender , MouseButtonEventArgs e )
            {
            if( sender is System.Windows.Shapes.Rectangle rect )
                {
                ReleaseCapture();
                int direction = 0;
                switch( rect.Name )
                    {
                    case "ResizeLeft":
                    direction = 1;
                    break;
                    case "ResizeRight":
                    direction = 2;
                    break;
                    case "ResizeTop":
                    direction = 3;
                    break;
                    case "ResizeTopLeft":
                    direction = 4;
                    break;
                    case "ResizeTopRight":
                    direction = 5;
                    break;
                    case "ResizeBottom":
                    direction = 6;
                    break;
                    case "ResizeBottomLeft":
                    direction = 7;
                    break;
                    case "ResizeBottomRight":
                    direction = 8;
                    break;
                    }
                SendMessage(new WindowInteropHelper(this).Handle , WM_SYSCOMMAND , (IntPtr)( 0xF000 + direction ) , IntPtr.Zero);
                e.Handled = true;
                }
            }

        // ================= 像素级对齐的磁吸核心 =================
        private void SyncTerminalPosition( object? sender , EventArgs? e )
            {
            // 【修改】如果终端没绑定，或者被“解锁”了，就果断放弃跟随
            if( _terminalHandle == IntPtr.Zero || !_isDocked )
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                IntPtr myHandle = new WindowInteropHelper(this).Handle;
                if( GetWindowRect(myHandle , out RECT myRect) )
                    {
                    PresentationSource source = PresentationSource.FromVisual(this);
                    double dpi = source != null ? source.CompositionTarget.TransformToDevice.M11 : 1.0;

                    int shadowMargin = (int)( 15 * dpi );
                    int visualTop = myRect.Top + shadowMargin;
                    int visualHeight = ( myRect.Bottom - myRect.Top ) - ( shadowMargin * 2 );
                    int visualRight = myRect.Right - shadowMargin;

                    SetWindowPos(_terminalHandle , IntPtr.Zero , visualRight , visualTop , (int)( 850 * dpi ) , visualHeight , SWP_NOZORDER | SWP_NOACTIVATE);
                    }
            }) , System.Windows.Threading.DispatcherPriority.Background);
            }

        // ================= 窗口关闭 & 联动销毁 =================
        private void Close_Click( object sender , RoutedEventArgs e ) => this.Close();

        protected override void OnClosed( EventArgs e )
            {
            base.OnClosed(e);
            try
                {
                SaveWindowSettings();

                string exePath = ExePathTextBox.Text.Trim();
                if( !string.IsNullOrEmpty(exePath) )
                    {
                    string exeName = Path.GetFileNameWithoutExtension(exePath);
                    foreach( Process p in Process.GetProcessesByName(exeName) )
                        p.Kill();
                    }

                if( _terminalHandle != IntPtr.Zero )
                    {
                    SendMessage(_terminalHandle , WM_CLOSE , IntPtr.Zero , IntPtr.Zero);
                    }
                }
            catch { }
            Application.Current.Shutdown();
            }

        // ================= 拖拽与浏览 =================
        private void Window_DragOver( object sender , DragEventArgs e )
            {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            }

        private void Window_Drop( object sender , DragEventArgs e )
            {
            if( e.Data.GetDataPresent(DataFormats.FileDrop) )
                {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if( files != null && files.Length > 0 )
                    {
                    string dropPath = files[0];
                    if( Directory.Exists(dropPath) )
                        PathTextBox.Text = dropPath;
                    else if( File.Exists(dropPath) )
                        {
                        if( Path.GetExtension(dropPath).ToLower() == ".exe" )
                            ExePathTextBox.Text = dropPath;
                        else
                            PathTextBox.Text = Path.GetDirectoryName(dropPath);
                        }
                    }
                }
            }

        private void Browse_Click( object sender , RoutedEventArgs e )
            {
            var dialog = new OpenFolderDialog { Title = "选择 Unity 项目根目录" };
            if( dialog.ShowDialog() == true )
                PathTextBox.Text = dialog.FolderName;
            }

        private void BrowseExe_Click( object sender , RoutedEventArgs e )
            {
            var dialog = new OpenFileDialog { Title = "选择前置服务程序" , Filter = "执行文件 (*.exe)|*.exe" };
            if( dialog.ShowDialog() == true )
                ExePathTextBox.Text = dialog.FileName;
            }

        // ================= 启动环境 =================
        private async void Launch_Click( object sender , RoutedEventArgs e )
            {
            string projPath = PathTextBox.Text.Trim();
            string exePath = ExePathTextBox.Text.Trim();

            if( string.IsNullOrEmpty(projPath) || !Directory.Exists(projPath) )
                {
                MessageBox.Show("请输入正确的项目路径！" , "错误" , MessageBoxButton.OK , MessageBoxImage.Warning);
                return;
                }

            if( !string.IsNullOrEmpty(exePath) && File.Exists(exePath) )
                {
                string exeName = Path.GetFileNameWithoutExtension(exePath);
                if( Process.GetProcessesByName(exeName).Length == 0 )
                    {
                    Process.Start(new ProcessStartInfo { FileName = exePath , UseShellExecute = true , WindowStyle = ProcessWindowStyle.Minimized });
                    await Task.Delay(1000);
                    }
                File.WriteAllText(ExeConfigFileName , exePath);
                }

            EnsureClaudeConfig(projPath);
            string claudeCmd = @"D:\TOOLS\DevTools\nodejs\npm_global\claude.cmd";
            string wtArguments = $"-d \"{projPath}\" pwsh.exe -NoExit -Command \"{claudeCmd}\"";

            try
                {
                Process.Start(new ProcessStartInfo
                    {
                    FileName = "wt.exe" ,
                    Arguments = wtArguments ,
                    UseShellExecute = true ,
                    WorkingDirectory = projPath
                    });
                SaveToRecent(projPath);

                await Task.Delay(1500);
                Process[] wts = Process.GetProcessesByName("WindowsTerminal");
                if( wts.Length > 0 )
                    {
                    _terminalHandle = wts[0].MainWindowHandle;
                    SyncTerminalPosition(null , null);
                    }
                }
            catch( Exception ex )
                {
                MessageBox.Show($"Windows Terminal 启动失败: {ex.Message}" , "系统错误");
                }
            }

        // ================= 发送指令 =================
        private async void SendCommand_Click( object sender , RoutedEventArgs e )
            {
            string promptText = CommandTextBox.Text.Trim();
            if( string.IsNullOrEmpty(promptText) )
                return;

            Clipboard.SetText(promptText);

            Process[] wts = Process.GetProcessesByName("WindowsTerminal");
            if( wts.Length == 0 )
                {
                MessageBox.Show("未检测到运行中的终端窗口，请先启动环境！" , "提示");
                return;
                }

            _terminalHandle = wts[0].MainWindowHandle;

            keybd_event(VK_CONTROL , 0 , KEYEVENTF_KEYUP , 0);
            keybd_event(0x10 , 0 , KEYEVENTF_KEYUP , 0);
            await Task.Delay(250);

            SetForegroundWindow(_terminalHandle);
            await Task.Delay(200);

            keybd_event(VK_CONTROL , 0 , 0 , 0);
            keybd_event(VK_V , 0 , 0 , 0);
            keybd_event(VK_V , 0 , KEYEVENTF_KEYUP , 0);
            keybd_event(VK_CONTROL , 0 , KEYEVENTF_KEYUP , 0);

            await Task.Delay(600);

            keybd_event(VK_RETURN , 0 , 0 , 0);
            keybd_event(VK_RETURN , 0 , KEYEVENTF_KEYUP , 0);
            await Task.Delay(50);
            keybd_event(VK_RETURN , 0 , 0 , 0);
            keybd_event(VK_RETURN , 0 , KEYEVENTF_KEYUP , 0);

            CommandTextBox.Text = "";
            }

        // ================= 历史记录辅助 =================
        private void DeleteRecent_Click( object sender , RoutedEventArgs e )
            {
            e.Handled = true;
            if( sender is System.Windows.Controls.Button btn && btn.DataContext is ProjectItem item )
                {
                _recentProjects.Remove(item);
                RecentListBox.ItemsSource = new List<ProjectItem>();
                RecentListBox.ItemsSource = _recentProjects;
                File.WriteAllText(ConfigFileName , JsonSerializer.Serialize(_recentProjects));
                }
            }

        private void LoadExePath()
            {
            if( File.Exists(ExeConfigFileName) )
                ExePathTextBox.Text = File.ReadAllText(ExeConfigFileName);
            }

        private void EnsureClaudeConfig( string path )
            {
            string configPath = Path.Combine(path , ".claude.json");
            if( !File.Exists(configPath) )
                {
                var defaultConfig = new { model = "claude-3-5-sonnet" , hasCompletedOnboarding = true };
                File.WriteAllText(configPath , JsonSerializer.Serialize(defaultConfig));
                }
            }

        private void SaveToRecent( string path )
            {
            if( _recentProjects.Any(p => p.Path == path) )
                return;
            _recentProjects.Insert(0 , new ProjectItem { Name = Path.GetFileName(path) , Path = path });
            _recentProjects = _recentProjects.Take(5).ToList();
            RecentListBox.ItemsSource = new List<ProjectItem>();
            RecentListBox.ItemsSource = _recentProjects;
            File.WriteAllText(ConfigFileName , JsonSerializer.Serialize(_recentProjects));
            }

        private void LoadRecentProjects()
            {
            if( File.Exists(ConfigFileName) )
                {
                _recentProjects = JsonSerializer.Deserialize<List<ProjectItem>>(File.ReadAllText(ConfigFileName)) ?? new List<ProjectItem>();
                RecentListBox.ItemsSource = _recentProjects;
                }
            }

        private void RecentListBox_MouseDoubleClick( object sender , MouseButtonEventArgs e )
            {
            if( RecentListBox.SelectedItem is ProjectItem item )
                {
                PathTextBox.Text = item.Path;
                Launch_Click(null , null);
                }
            }
        }

    public class ProjectItem
        {
        public string Name { get; set; }
        public string Path { get; set; }
        }

    public class WindowSettings
        {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        }
    }