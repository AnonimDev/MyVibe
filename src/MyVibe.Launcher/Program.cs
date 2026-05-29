using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

const string ServerUrl = "http://93.95.97.162:5000";

AllocConsole();

var appDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "MyVibe");
var versionFile = Path.Combine(appDir, ".version");
var targetExe = Path.Combine(appDir, "MyVibe.exe");

Directory.CreateDirectory(appDir);

var localHash = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : null;
var hasLocalInstall = File.Exists(targetExe);

try
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

    Console.Write("Проверка обновлений... ");
    var checkResponse = await http.GetAsync($"{ServerUrl}/api/update/check");

    if (!checkResponse.IsSuccessStatusCode)
    {
        Console.WriteLine("сервер недоступен.");
        if (hasLocalInstall) { Launch(targetExe, appDir); return; }
        Console.WriteLine("Локальная версия не найдена. Невозможно запустить без сервера.");
        Console.ReadKey();
        return;
    }

    var json = await checkResponse.Content.ReadAsStringAsync();
    var remoteHash = JsonDocument.Parse(json).RootElement.GetProperty("hash").GetString();

    if (remoteHash == localHash && hasLocalInstall)
    {
        Console.WriteLine("актуальная версия.");
        Launch(targetExe, appDir);
        return;
    }

    Console.WriteLine("доступно обновление!");
    Console.Write("Скачивание... ");

    using var downloadHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    using var downloadResponse = await downloadHttp.GetAsync(
        $"{ServerUrl}/api/update/download",
        HttpCompletionOption.ResponseHeadersRead);
    downloadResponse.EnsureSuccessStatusCode();

    var totalBytes = downloadResponse.Content.Headers.ContentLength;
    var tempZip = Path.Combine(appDir, "update.zip");

    await using (var contentStream = await downloadResponse.Content.ReadAsStreamAsync())
    await using (var fileStream = File.Create(tempZip))
    {
        var buffer = new byte[81920];
        long downloaded = 0;
        int bytesRead;
        while ((bytesRead = await contentStream.ReadAsync(buffer)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead));
            downloaded += bytesRead;
            if (totalBytes.HasValue)
                Console.Write($"\rСкачивание... {downloaded * 100 / totalBytes.Value}%  ");
            else
                Console.Write($"\rСкачивание... {downloaded / 1024 / 1024} MB  ");
        }
    }
    Console.WriteLine("\rСкачивание... готово.       ");

    var zipBytes = await File.ReadAllBytesAsync(tempZip);
    var computedHash = Convert.ToHexString(MD5.HashData(zipBytes));

    if (!string.Equals(computedHash, remoteHash, StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("Ошибка: файл повреждён. Запуск существующей версии.");
        File.Delete(tempZip);
        if (hasLocalInstall) Launch(targetExe, appDir);
        else Console.ReadKey();
        return;
    }

    // Kill running instance before extraction
    foreach (var proc in Process.GetProcessesByName("MyVibe"))
    {
        try { if (proc.MainModule?.FileName == targetExe) proc.Kill(); } catch { }
    }

    Console.Write("Установка... ");
    var credFile = Path.Combine(appDir, "credentials.dat");
    foreach (var file in Directory.GetFiles(appDir))
    {
        if (file == tempZip || file == versionFile || file == credFile) continue;
        try { File.Delete(file); } catch { }
    }
    foreach (var dir in Directory.GetDirectories(appDir))
    {
        if (Path.GetFileName(dir) == "logs") continue;
        try { Directory.Delete(dir, true); } catch { }
    }

    ZipFile.ExtractToDirectory(tempZip, appDir, overwriteFiles: true);
    File.Delete(tempZip);
    File.WriteAllText(versionFile, computedHash);
    Console.WriteLine("готово.");

    Launch(targetExe, appDir);
}
catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
{
    Console.WriteLine($"Ошибка сети: {ex.Message}");
    if (hasLocalInstall)
    {
        Console.WriteLine("Запуск существующей версии...");
        Launch(targetExe, appDir);
    }
    else
    {
        Console.WriteLine("Локальная версия не найдена. Проверьте подключение.");
        Console.ReadKey();
    }
}

static void Launch(string exe, string workDir)
{
    Process.Start(new ProcessStartInfo
    {
        FileName = exe,
        UseShellExecute = false,
        WorkingDirectory = workDir
    });
}

[DllImport("kernel32.dll")]
static extern bool AllocConsole();