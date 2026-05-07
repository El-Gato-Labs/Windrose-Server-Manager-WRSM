using System.Diagnostics;
using System.Text;

namespace WRSM.Server.Operations;

public interface IFolderPicker
{
    Task<FolderPickerResult> PickFolderAsync(string title, CancellationToken cancellationToken = default);

    Task<FolderPickerResult> PickFileAsync(
        string title,
        string filter,
        string fileName,
        CancellationToken cancellationToken = default);
}

public sealed class WindowsFolderPicker : IFolderPicker
{
    public async Task<FolderPickerResult> PickFolderAsync(string title, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FolderPickerResult(false, null, "Folder picker is only available on Windows.");
        }

        var script = """
            Add-Type -AssemblyName System.Windows.Forms
            $owner = New-Object System.Windows.Forms.Form
            $owner.TopMost = $true
            $owner.StartPosition = 'CenterScreen'
            $owner.ShowInTaskbar = $false
            $owner.WindowState = 'Minimized'
            $dialog = New-Object System.Windows.Forms.FolderBrowserDialog
            $dialog.Description = $env:WRSM_FOLDER_PICKER_TITLE
            $dialog.UseDescriptionForTitle = $true
            $dialog.ShowNewFolderButton = $true
            $result = $dialog.ShowDialog($owner)
            if ($result -eq [System.Windows.Forms.DialogResult]::OK) {
              [Console]::Out.WriteLine($dialog.SelectedPath)
            }
            $dialog.Dispose()
            $owner.Dispose()
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -STA -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["WRSM_FOLDER_PICKER_TITLE"] = title;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return new FolderPickerResult(false, null, "Folder picker could not be started.");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var selectedPath = (await outputTask).Trim();
        var error = (await errorTask).Trim();
        if (process.ExitCode != 0)
        {
            return new FolderPickerResult(false, null, string.IsNullOrWhiteSpace(error) ? "Folder picker failed." : error);
        }

        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return new FolderPickerResult(false, null, "No folder selected.");
        }

        return new FolderPickerResult(true, selectedPath, "");
    }

    public async Task<FolderPickerResult> PickFileAsync(
        string title,
        string filter,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FolderPickerResult(false, null, "File picker is only available on Windows.");
        }

        var script = """
            Add-Type -AssemblyName System.Windows.Forms
            $owner = New-Object System.Windows.Forms.Form
            $owner.TopMost = $true
            $owner.StartPosition = 'CenterScreen'
            $owner.ShowInTaskbar = $false
            $owner.WindowState = 'Minimized'
            $dialog = New-Object System.Windows.Forms.OpenFileDialog
            $dialog.Title = $env:WRSM_FILE_PICKER_TITLE
            $dialog.Filter = $env:WRSM_FILE_PICKER_FILTER
            $dialog.CheckFileExists = $true
            $dialog.Multiselect = $false
            if (-not [string]::IsNullOrWhiteSpace($env:WRSM_FILE_PICKER_FILE_NAME)) {
              $dialog.FileName = $env:WRSM_FILE_PICKER_FILE_NAME
            }
            $result = $dialog.ShowDialog($owner)
            if ($result -eq [System.Windows.Forms.DialogResult]::OK) {
              [Console]::Out.WriteLine($dialog.FileName)
            }
            $dialog.Dispose()
            $owner.Dispose()
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -STA -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.Environment["WRSM_FILE_PICKER_TITLE"] = title;
        startInfo.Environment["WRSM_FILE_PICKER_FILTER"] = filter;
        startInfo.Environment["WRSM_FILE_PICKER_FILE_NAME"] = fileName;

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            return new FolderPickerResult(false, null, "File picker could not be started.");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var selectedPath = (await outputTask).Trim();
        var error = (await errorTask).Trim();
        if (process.ExitCode != 0)
        {
            return new FolderPickerResult(false, null, string.IsNullOrWhiteSpace(error) ? "File picker failed." : error);
        }

        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return new FolderPickerResult(false, null, "No file selected.");
        }

        return new FolderPickerResult(true, selectedPath, "");
    }
}

public sealed record FolderPickerResult(bool Success, string? Path, string Message);
