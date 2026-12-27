using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AMRemote;

/// <summary>
/// 配对与配置管理。配置保存在 %APPDATA%\AMRemote\config.json。
/// 配对用 PIN 码：首次连接前端输入 PIN，验证通过后服务端生成一个
/// 随机 token 持久化到"已记住设备"列表，之后前端带 token 即可免 PIN 连接。
/// </summary>
public sealed class AppConfig
{
    public int Port { get; set; } = 8675;
    public string Pin { get; set; } = "";
    public List<string> RememberedDevices { get; set; } = new(); // 存 token 哈希
    public bool AutoLaunchAppleMusic { get; set; } = true;

    private static readonly string ConfigDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AMRemote");
    private static readonly string ConfigPath = Path.Combine(ConfigDir, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var txt = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(txt);
                if (cfg != null)
                {
                    if (string.IsNullOrEmpty(cfg.Pin)) cfg.Pin = GeneratePin();
                    return cfg;
                }
            }
        }
        catch { }

        // 默认：随机生成一个 6 位 PIN
        var c = new AppConfig { Pin = GeneratePin() };
        c.Save();
        return c;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static string GeneratePin()
    {
        var bytes = RandomNumberGenerator.GetBytes(4);
        var n = BitConverter.ToUInt32(bytes) % 900000 + 100000; // 6 位
        return n.ToString();
    }

    /// <summary>校验 PIN（恒定时间比较，防时序攻击）</summary>
    public bool VerifyPin(string input)
    {
        var a = Encoding.UTF8.GetBytes(input?.Trim() ?? "");
        var b = Encoding.UTF8.GetBytes(Pin);
        return FixedTimeEquals(a, b);
    }

    private static bool FixedTimeEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    /// <summary>生成并记住一个新设备的 token，返回明文 token（只发给该设备一次）</summary>
    public string RememberDevice(string name)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        RememberedDevices.Add(Hash(token));
        Save();
        return token;
    }

    /// <summary>校验 token 是否已被记住</summary>
    public bool IsTokenKnown(string token)
    {
        var h = Hash(token ?? "");
        return RememberedDevices.Contains(h);
    }

    public static string Hash(string s)
    {
        using var sha = SHA256.Create();
        return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(s)));
    }
}
