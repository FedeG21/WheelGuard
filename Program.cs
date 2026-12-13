namespace WheelGuard;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(true, @"Local\WheelGuard_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
    }
}

internal sealed class DeviceChangeWindow : NativeWindow, IDisposable
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;

    public event EventHandler? DeviceNodesChanged;

    public DeviceChangeWindow()
    {
        CreateHandle(new CreateParams());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_DEVICECHANGE && m.WParam == (IntPtr)DBT_DEVNODES_CHANGED)
        {
            DeviceNodesChanged?.Invoke(this, EventArgs.Empty);
        }

        base.WndProc(ref m);
    }

    public void Dispose()
    {
        DestroyHandle();
    }
}

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly Icon? _customIcon;
    private readonly NotifyIcon _trayIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _devicesMenuItem;
    private readonly ToolStripMenuItem _blockItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly DeviceChangeWindow _deviceChangeWindow;
    private readonly System.Windows.Forms.Timer _debounceTimer;

    private readonly AppConfig _config;
    private bool _updatingMenu;
    private string? _lastError;

    public TrayApplicationContext()
    {
        StartupManager.RemoveLegacyRunEntry();
        StartupManager.EnsureConfiguredOnFirstRun();

        _config = ConfigManager.Load();
        if (_config.BlockedDeviceKeys.Count == 0)
        {
            List<ConsumerHidDevice> initialDevices = HeadsetHidController.ListConsumerDevices();
            List<string> alreadyDisabled = initialDevices
                .Where(d => d.IsDisabled)
                .Select(d => d.DeviceKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (alreadyDisabled.Count > 0)
            {
                _config.BlockedDeviceKeys.AddRange(alreadyDisabled);
                ConfigManager.Save(_config);
            }
        }

        _statusItem = new ToolStripMenuItem("Estado: Verificando...")
        {
            Enabled = false
        };

        _devicesMenuItem = new ToolStripMenuItem("Dispositivos (ruedita/volumen)");

        _blockItem = new ToolStripMenuItem("Bloqueo activo")
        {
            CheckOnClick = true,
            Checked = _config.BlockingEnabled
        };
        _blockItem.CheckedChanged += (_, _) =>
        {
            if (_updatingMenu)
            {
                return;
            }

            _config.BlockingEnabled = _blockItem.Checked;
            ConfigManager.Save(_config);
            ApplyBlockingState();
        };

        _startupItem = new ToolStripMenuItem("Iniciar con Windows (sin UAC)")
        {
            CheckOnClick = true,
            Checked = StartupManager.IsEnabled()
        };
        _startupItem.CheckedChanged += (_, _) =>
        {
            if (_updatingMenu)
            {
                return;
            }

            bool desired = _startupItem.Checked;
            (bool success, string? error) = StartupManager.SetEnabled(desired);
            if (!success)
            {
                _updatingMenu = true;
                _startupItem.Checked = !desired;
                _updatingMenu = false;

                if (!string.IsNullOrWhiteSpace(error))
                {
                    _trayIcon?.ShowBalloonTip(4000, "WheelGuard", error, ToolTipIcon.Warning);
                }
            }
        };

        var exitItem = new ToolStripMenuItem("Salir");
        exitItem.Click += (_, _) => ExitApplication();

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _statusItem,
            new ToolStripSeparator(),
            _devicesMenuItem,
            _blockItem,
            _startupItem,
            new ToolStripSeparator(),
            exitItem
        });
        menu.Opening += (_, _) => RefreshMenuState();

        _customIcon = LoadTrayIcon();
        _trayIcon = new NotifyIcon
        {
            Icon = _customIcon ?? SystemIcons.Shield,
            ContextMenuStrip = menu,
            Visible = true
        };

        _debounceTimer = new System.Windows.Forms.Timer
        {
            Interval = 500
        };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            if (_config.BlockingEnabled)
            {
                (_, _lastError) = HeadsetHidController.SyncBlockedDevices(_config.BlockedDeviceKeys);
            }
            UpdateStatusText();
        };

        _deviceChangeWindow = new DeviceChangeWindow();
        _deviceChangeWindow.DeviceNodesChanged += (_, _) =>
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        };

        ApplyBlockingState();
    }

    private void ApplyBlockingState()
    {
        if (_config.BlockingEnabled)
        {
            (_, _lastError) = HeadsetHidController.SyncBlockedDevices(_config.BlockedDeviceKeys);
        }
        else
        {
            _lastError = null;
            foreach (string key in _config.BlockedDeviceKeys)
            {
                (bool ok, string? err) = HeadsetHidController.SetDeviceBlocked(key, block: false);
                if (!ok && err is not null)
                {
                    _lastError = err;
                }
            }
        }

        UpdateStatusText();
    }

    private void RefreshMenuState()
    {
        List<ConsumerHidDevice> devices = HeadsetHidController.ListConsumerDevices();
        PopulateDevicesSubmenu(devices);
        UpdateStatusText(devices);

        _updatingMenu = true;
        _blockItem.Checked = _config.BlockingEnabled;
        _startupItem.Checked = StartupManager.IsEnabled();
        _updatingMenu = false;
    }

    private void PopulateDevicesSubmenu(List<ConsumerHidDevice> detectedDevices)
    {
        _devicesMenuItem.DropDownItems.Clear();

        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (ConsumerHidDevice device in detectedDevices)
        {
            seenKeys.Add(device.DeviceKey);
            bool isSelected = _config.BlockedDeviceKeys.Contains(device.DeviceKey, StringComparer.OrdinalIgnoreCase);

            var item = new ToolStripMenuItem(device.DisplayName)
            {
                Checked = isSelected,
                ToolTipText = device.DeviceKey
            };
            item.Click += (_, _) => ToggleDeviceSelection(device.DeviceKey);
            _devicesMenuItem.DropDownItems.Add(item);
        }

        foreach (string savedKey in _config.BlockedDeviceKeys)
        {
            if (seenKeys.Contains(savedKey))
            {
                continue;
            }

            var offlineItem = new ToolStripMenuItem($"{savedKey} (desconectado)")
            {
                Checked = true
            };
            offlineItem.Click += (_, _) => ToggleDeviceSelection(savedKey);
            _devicesMenuItem.DropDownItems.Add(offlineItem);
        }

        if (_devicesMenuItem.DropDownItems.Count == 0)
        {
            _devicesMenuItem.DropDownItems.Add(new ToolStripMenuItem("No se detectaron dispositivos HID de volumen")
            {
                Enabled = false
            });
        }
    }

    private void ToggleDeviceSelection(string deviceKey)
    {
        int existingIndex = _config.BlockedDeviceKeys.FindIndex(k => string.Equals(k, deviceKey, StringComparison.OrdinalIgnoreCase));
        bool nowSelected;

        if (existingIndex >= 0)
        {
            _config.BlockedDeviceKeys.RemoveAt(existingIndex);
            nowSelected = false;
        }
        else
        {
            _config.BlockedDeviceKeys.Add(deviceKey.ToUpperInvariant());
            nowSelected = true;
        }

        ConfigManager.Save(_config);

        if (_config.BlockingEnabled)
        {
            (bool ok, string? err) = HeadsetHidController.SetDeviceBlocked(deviceKey, block: nowSelected);
            _lastError = ok ? null : err;
        }
        else
        {
            _lastError = null;
        }

        UpdateStatusText();
    }

    private void UpdateStatusText(List<ConsumerHidDevice>? devices = null)
    {
        devices ??= HeadsetHidController.ListConsumerDevices();

        int activeBlocked = devices.Count(d =>
            d.IsDisabled &&
            _config.BlockedDeviceKeys.Contains(d.DeviceKey, StringComparer.OrdinalIgnoreCase));

        string statusText;
        string tooltipText;

        if (!string.IsNullOrWhiteSpace(_lastError))
        {
            statusText = $"Error: {_lastError}";
            tooltipText = "WheelGuard - Error al cambiar estado";
        }
        else if (_config.BlockedDeviceKeys.Count == 0)
        {
            statusText = "Sin dispositivos seleccionados";
            tooltipText = "WheelGuard - Elegí un auricular en el menú";
        }
        else if (!_config.BlockingEnabled)
        {
            statusText = "Bloqueo pausado";
            tooltipText = "WheelGuard - Bloqueo pausado";
        }
        else
        {
            statusText = $"Activos bloqueados: {activeBlocked}";
            tooltipText = $"WheelGuard - Bloqueo activo ({activeBlocked})";
        }

        _statusItem.Text = statusText;
        _trayIcon.Text = tooltipText.Length > 63 ? tooltipText[..63] : tooltipText;
    }

    private static Icon? LoadTrayIcon()
    {
        using Stream? stream = typeof(Program).Assembly.GetManifestResourceStream("WheelGuard.app.ico");
        if (stream is null)
        {
            return null;
        }

        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    private void ExitApplication()
    {
        _debounceTimer.Stop();
        _debounceTimer.Dispose();
        _deviceChangeWindow.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _customIcon?.Dispose();
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _debounceTimer.Dispose();
            _deviceChangeWindow.Dispose();
            _trayIcon.Dispose();
            _customIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
