using UniGetUI.Extensions.Drivers;

namespace UniGetUI.Extensions.Drivers.Tests;

public class DriverScanDeviceMatchingTests
{
    private sealed class FakeSystemRunner(string fakes) : IDriverScriptRunner
    {
        private readonly PowerShellDriverScriptRunner _powerShell = new(() => throw new InvalidOperationException("The scan must not elevate."));

        public Task<ScriptOutput> RunAsync(string script, bool elevated, CancellationToken cancellationToken)
            => _powerShell.RunAsync(fakes + script, elevated, cancellationToken);
    }

    private const string Plumbing = """
        function Fake-NewObject {
            param([string]$ComObject)
            if ($ComObject -ne 'Microsoft.Update.Session') { throw "Unexpected COM object $ComObject" }
            $searcher = [pscustomobject]@{} | Add-Member -PassThru ScriptMethod Search { param($criteria) [pscustomobject]@{ Updates = $FakeUpdates } }
            return [pscustomobject]@{ ClientApplicationID = $null; Searcher = $searcher } | Add-Member -PassThru ScriptMethod CreateUpdateSearcher { $this.Searcher }
        }
        function Fake-PnpDevice { $FakeDevices }
        function Fake-PnpDeviceProperty {
            param([string]$InstanceId, [string[]]$KeyName)
            $driver = $FakeDrivers[$InstanceId]
            foreach ($key in $KeyName) {
                $data = $null
                if ($driver -and $key -eq 'DEVPKEY_Device_DriverVersion') { $data = $driver.Version }
                if ($driver -and $key -eq 'DEVPKEY_Device_DriverDate') { $data = $driver.Date }
                [pscustomobject]@{ InstanceId = $InstanceId; KeyName = $key; Data = $data }
            }
        }
        Set-Alias New-Object Fake-NewObject
        Set-Alias Get-PnpDevice Fake-PnpDevice
        Set-Alias Get-PnpDeviceProperty Fake-PnpDeviceProperty
        $FakeUpdates = @([pscustomobject]@{
            Identity = [pscustomobject]@{ UpdateID = '0b8c1f5e-2d3a-4c6b-9e7f-1a2b3c4d5e6f'; RevisionNumber = 1 }
            Title = 'Realtek - Net - 11.19.602.2025'
            DriverHardwareID = 'usb\vid_0bda&pid_8153&rev_3000'
        })

        """;

    private static async Task<DriverUpdate> ScanAsync(string devices)
    {
        IReadOnlyList<DriverUpdate> updates = await new DriverUpdateService(new FakeSystemRunner(Plumbing + devices)).ScanAsync();
        return Assert.Single(updates);
    }

    [WindowsFact]
    public async Task AnUnpluggedDeviceStillGivesItsInstalledDriver()
    {
        DriverUpdate update = await ScanAsync("""
            $FakeDevices = @(
                [pscustomobject]@{ Name = 'Realtek USB GbE Family Controller'; InstanceId = 'USB\VID_0BDA&PID_8153\UNPLUGGED'; Present = $false; HardwareID = @('USB\VID_0BDA&PID_8153&REV_3000', 'USB\VID_0BDA&PID_8153'); CompatibleID = @() }
            )
            $FakeDrivers = @{ 'USB\VID_0BDA&PID_8153\UNPLUGGED' = @{ Version = '10.19.705.2017'; Date = [datetime]'2017-07-05' } }

            """);

        Assert.Equal("Realtek USB GbE Family Controller", update.DeviceName);
        Assert.Equal("10.19.705.2017", update.InstalledVersion);
        Assert.Equal("2017-07-05", update.InstalledDate);
    }

    [WindowsFact]
    public async Task AConnectedDeviceWinsOverAnUnpluggedOneListedBeforeIt()
    {
        DriverUpdate update = await ScanAsync("""
            $FakeDevices = @(
                [pscustomobject]@{ Name = 'Old adapter'; InstanceId = 'USB\VID_0BDA&PID_8153\UNPLUGGED'; Present = $false; HardwareID = @('USB\VID_0BDA&PID_8153&REV_3000'); CompatibleID = @() },
                [pscustomobject]@{ Name = 'Connected adapter'; InstanceId = 'USB\VID_0BDA&PID_8153\CONNECTED'; Present = $true; HardwareID = @('USB\VID_0BDA&PID_8153&REV_3000'); CompatibleID = @() }
            )
            $FakeDrivers = @{
                'USB\VID_0BDA&PID_8153\UNPLUGGED' = @{ Version = '10.19.705.2017'; Date = [datetime]'2017-07-05' }
                'USB\VID_0BDA&PID_8153\CONNECTED' = @{ Version = '11.19.602.2025'; Date = [datetime]'2025-06-02' }
            }

            """);

        Assert.Equal("Connected adapter", update.DeviceName);
        Assert.Equal("11.19.602.2025", update.InstalledVersion);
        Assert.Equal("2025-06-02", update.InstalledDate);
    }

    [WindowsFact]
    public async Task ADeviceWithoutADriverKeepsItsNameAndAnUnknownVersion()
    {
        DriverUpdate update = await ScanAsync("""
            $FakeDevices = @(
                [pscustomobject]@{ Name = 'Unknown device'; InstanceId = 'USB\VID_0BDA&PID_8153\NODRIVER'; Present = $true; HardwareID = @(); CompatibleID = @('USB\VID_0BDA&PID_8153&REV_3000') }
            )
            $FakeDrivers = @{}

            """);

        Assert.Equal("Unknown device", update.DeviceName);
        Assert.Null(update.InstalledVersion);
        Assert.Null(update.InstalledDate);
    }
}
