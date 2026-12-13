using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;
using S2F.RaceDayCheckout.Core.Services;

namespace S2F.RaceDayCheckout.Services;

/// <summary>
/// Laptop test link to one finish clock. One key at a time, write without response, wait for 04.
/// </summary>
public sealed class FinishClockRadio : IAsyncDisposable
{
    private readonly TimeSpan _ackWait = TimeSpan.FromMilliseconds(1900);
    private BluetoothLEAdvertisementWatcher? _watcher;
    private BluetoothLEDevice? _device;
    private GattDeviceService? _service;
    private GattCharacteristic? _characteristic;
    private TaskCompletionSource<bool>? _ack;
    private string _connectedName = string.Empty;
    private int _work;

    public event Action<ulong, string, int>? Sighted;
    public event Action<string>? Logged;
    public event Action<bool>? LinkChanged;

    public bool IsScanning =>
        _watcher?.Status == BluetoothLEAdvertisementWatcherStatus.Started;

    public bool IsConnected => _characteristic is not null;

    public bool IsBusy => Volatile.Read(ref _work) != 0;

    /// <summary>One programmer at a time. A second caller should cancel or wait.</summary>
    public bool TryBeginWork() => Interlocked.CompareExchange(ref _work, 1, 0) == 0;

    public void EndWork() => Interlocked.Exchange(ref _work, 0);

    public bool CanDisconnect => _device is not null;

    public string ConnectedName => _connectedName;

    public string? StartScan()
    {
        StopScan();
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher
            {
                ScanningMode = BluetoothLEScanningMode.Active
            };
            watcher.Received += OnReceived;
            watcher.Stopped += OnStopped;
            _watcher = watcher;
            watcher.Start();
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Aborted)
            {
                StopScan();
                return "Bluetooth is off, or this PC has no LE radio.";
            }

            return null;
        }
        catch (Exception ex)
        {
            StopScan();
            return "Scan failed. " + ex.Message;
        }
    }

    public void StopScan()
    {
        var watcher = _watcher;
        _watcher = null;
        if (watcher is null)
            return;
        watcher.Received -= OnReceived;
        watcher.Stopped -= OnStopped;
        try
        {
            if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started)
                watcher.Stop();
        }
        catch (Exception ex)
        {
            Log("Scan stop failed. " + ex.Message);
        }
    }

    public async Task<string?> ConnectAsync(ulong address, string name)
    {
        await DisconnectAsync();
        StopScan();
        try
        {
            var device = await BluetoothLEDevice.FromBluetoothAddressAsync(address);
            if (device is null)
                return "Bluetooth could not open that clock.";

            _device = device;
            _connectedName = name;
            device.ConnectionStatusChanged += OnConnectionStatus;

            var services = await device.GetGattServicesForUuidAsync(
                FinishClockProtocol.ServiceId,
                BluetoothCacheMode.Uncached);
            if (services.Status != GattCommunicationStatus.Success)
            {
                await DisconnectAsync();
                return "Could not read the clock (" + services.Status + "). Close the phone app if it is still connected.";
            }

            if (services.Services.Count == 0)
            {
                await DisconnectAsync();
                return "This device is not a clock.";
            }

            _service = services.Services[0];
            for (var i = 1; i < services.Services.Count; i++)
                services.Services[i].Dispose();

            var chars = await _service.GetCharacteristicsForUuidAsync(
                FinishClockProtocol.CharacteristicId,
                BluetoothCacheMode.Uncached);
            if (chars.Status != GattCommunicationStatus.Success)
            {
                await DisconnectAsync();
                return "This device is not a clock (" + chars.Status + ").";
            }

            if (chars.Characteristics.Count == 0)
            {
                await DisconnectAsync();
                return "This device is not a clock.";
            }

            _characteristic = chars.Characteristics[0];
            _characteristic.ValueChanged += OnValueChanged;
            var notify = await _characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
            if (notify != GattCommunicationStatus.Success)
            {
                await DisconnectAsync();
                return "Could not listen to the clock (" + notify + ").";
            }

            Log("Connected to " + name + " " + FinishClockProtocol.FormatBluetoothAddress(address));
            LinkChanged?.Invoke(true);
            return null;
        }
        catch (Exception ex)
        {
            await DisconnectAsync();
            return "Connect failed. " + ex.Message;
        }
    }

    public async Task DisconnectAsync()
    {
        var characteristic = _characteristic;
        _characteristic = null;
        _ack?.TrySetResult(false);
        _ack = null;
        if (characteristic is not null)
        {
            characteristic.ValueChanged -= OnValueChanged;
            try
            {
                await characteristic.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.None);
            }
            catch
            {
                // The link is already gone.
            }
        }

        if (_device is not null)
            _device.ConnectionStatusChanged -= OnConnectionStatus;

        try { _service?.Dispose(); } catch { /* already closed */ }
        _service = null;
        try { _device?.Dispose(); } catch { /* already closed */ }
        _device = null;

        if (_connectedName.Length > 0)
        {
            _connectedName = string.Empty;
            LinkChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Sends each key only after the clock answers 04, then waits the step pause.
    /// A missed answer is sent again. Start is not included unless it is one of the steps.
    /// </summary>
    public async Task<string> SendStepsAsync(
        IReadOnlyList<FinishClockProtocol.Step> steps,
        string label,
        Action<int, int>? progress,
        CancellationToken cancel)
    {
        try
        {
            for (var i = 0; i < steps.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (!IsConnected)
                    return label + " stopped. The clock disconnected.";

                progress?.Invoke(i + 1, steps.Count);
                var landed = false;
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    if (attempt > 0)
                        Log("Sending this key again…");
                    if (await WriteKeyAsync(steps[i].Key, cancel))
                    {
                        landed = true;
                        break;
                    }

                    if (!IsConnected || cancel.IsCancellationRequested)
                        return label + " stopped. The clock disconnected.";
                    await Task.Delay(400, cancel);
                }

                if (!landed)
                {
                    return label + " stopped on step " + (i + 1) + " of " + steps.Count
                        + ". The clock did not confirm that key.";
                }

                if (steps[i].PauseMs > 0)
                    await Task.Delay(steps[i].PauseMs, cancel);
            }

            return label + " finished.";
        }
        catch (OperationCanceledException)
        {
            return label + " stopped.";
        }
    }

    public async Task<string> SendAsync(byte key, string label)
    {
        var characteristic = _characteristic;
        if (characteristic is null)
            return "Not connected.";

        var frame = FinishClockProtocol.Frame(key);
        var option = characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ack = ack;
        try
        {
            GattCommunicationStatus status;
            using (var writer = new DataWriter())
            {
                writer.WriteBytes(frame);
                status = await characteristic.WriteValueAsync(writer.DetachBuffer(), option);
            }

            Log(label + " " + Hex(frame) + (option == GattWriteOption.WriteWithoutResponse ? "" : " (write with response)"));
            if (status != GattCommunicationStatus.Success)
                return label + " was not sent (" + status + ").";

            var done = await Task.WhenAny(ack.Task, Task.Delay(_ackWait));
            var acked = done == ack.Task && ack.Task.IsCompletedSuccessfully && ack.Task.Result;
            return acked
                ? label + " sent. Clock answered."
                : label + " sent. No answer from the clock.";
        }
        catch (Exception ex)
        {
            return label + " failed. " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_ack, ack))
                _ack = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        StopScan();
        await DisconnectAsync();
    }

    private void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        var name = FinishClockProtocol.CleanName(args.Advertisement.LocalName);
        var clockName = FinishClockProtocol.IsClockName(name);
        var hasService = false;
        foreach (var id in args.Advertisement.ServiceUuids)
        {
            if (id == FinishClockProtocol.ServiceId)
            {
                hasService = true;
                break;
            }
        }

        if (!clockName && !hasService)
            return;
        if (!clockName)
        {
            var address = FinishClockProtocol.FormatBluetoothAddress(args.BluetoothAddress);
            name = name.Length == 0 ? "Unnamed " + address : name + " " + address;
        }

        Sighted?.Invoke(args.BluetoothAddress, name, args.RawSignalStrengthInDBm);
    }

    private void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        if (args.Error != BluetoothError.Success)
            Log("Scan stopped. " + args.Error);
    }

    private void OnConnectionStatus(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Connected)
            return;
        var characteristic = _characteristic;
        _characteristic = null;
        if (characteristic is not null)
            characteristic.ValueChanged -= OnValueChanged;
        _ack?.TrySetResult(false);
        Log("Disconnected.");
        LinkChanged?.Invoke(false);
    }

    private void OnValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var buffer = args.CharacteristicValue;
        var bytes = new byte[(int)buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer))
            reader.ReadBytes(bytes);
        Log("Clock " + Hex(bytes));
        if (FinishClockProtocol.IsAck(bytes))
            _ack?.TrySetResult(true);
    }

    private async Task<bool> WriteKeyAsync(byte key, CancellationToken cancel)
    {
        var characteristic = _characteristic;
        if (characteristic is null)
            return false;

        var frame = FinishClockProtocol.Frame(key);
        var option = characteristic.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
            ? GattWriteOption.WriteWithoutResponse
            : GattWriteOption.WriteWithResponse;
        var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ack = ack;
        try
        {
            cancel.ThrowIfCancellationRequested();
            GattCommunicationStatus status;
            using (var writer = new DataWriter())
            {
                writer.WriteBytes(frame);
                status = await characteristic.WriteValueAsync(writer.DetachBuffer(), option);
            }

            var shown = Hex(frame);
            Log(shown + (option == GattWriteOption.WriteWithoutResponse ? "" : " (write with response)"));
            if (status != GattCommunicationStatus.Success)
            {
                Log("Write failed " + status);
                return false;
            }

            if (await AckArrivedAsync(ack, TimeSpan.FromMilliseconds(1500), cancel))
            {
                Log(shown + " ok");
                return true;
            }

            if (!IsConnected)
                return false;

            if (await AckArrivedAsync(ack, TimeSpan.FromMilliseconds(400), cancel))
            {
                Log(shown + " ok");
                return true;
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log("Write failed. " + ex.Message);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_ack, ack))
                _ack = null;
        }
    }

    private static async Task<bool> AckArrivedAsync(
        TaskCompletionSource<bool> ack,
        TimeSpan wait,
        CancellationToken cancel)
    {
        var done = await Task.WhenAny(ack.Task, Task.Delay(wait, cancel));
        return done == ack.Task && ack.Task.IsCompletedSuccessfully && ack.Task.Result;
    }

    private void Log(string line) => Logged?.Invoke(line);

    private static string Hex(byte[] bytes) =>
        string.Join(' ', bytes.Select(b => b.ToString("X2")));
}
