// While It Cooks (reels.exe): opens a short-video window while Claude Code works, closes it when done.
// Idea borrowed from Gurugokul05/doomscroller (MIT). See README.md for how it behaves.
// Built with the C# 5 compiler that ships with Windows (build.ps1), so no newer syntax.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    public static readonly string Home = Path.GetFullPath(
        Environment.GetEnvironmentVariable("REELS_HOME") ?? AppDomain.CurrentDomain.BaseDirectory);
    public static readonly bool Fake = Environment.GetEnvironmentVariable("REELS_FAKE") == "1";
    public static string OffFlag { get { return Path.Combine(Home, "off.flag"); } }
    public static string OnlyFile { get { return Path.Combine(Home, "only.txt"); } } // the one site to stick to, if any

    /// Switched off? off.flag is empty for "until I say so", or holds the time "reels off 1h" runs out.
    public static bool IsOff()
    {
        try
        {
            if (!File.Exists(OffFlag)) return false;
            string text = File.ReadAllText(OffFlag).Trim();
            DateTime until;
            if (text == "" || !DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out until)) return true;
            if (DateTime.UtcNow < until.ToUniversalTime()) return true;
            File.Delete(OffFlag);
            return false;
        }
        catch { return File.Exists(OffFlag); }
    }

    static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

    static int Main(string[] args)
    {
        string command = args.Length > 0 ? args[0] : "";
        try
        {
            switch (command)
            {
                case "hook": Hook(); return 0;
                case "daemon": Daemon.Run(); return 0;
                case "status":
                    string reply = Client.Send("status", 300);
                    Print(reply ?? Json.Serialize(new Dictionary<string, object> {
                        { "running", false }, { "off", IsOff() }, { "window", "none" }, { "sessions", 0 } }));
                    return 0;
                case "stop": Client.Stop(); return 0;
                case "guide": Page.Show("guide", ""); return 0;
                case "install": return Installer.Run(true);
                case "uninstall": return Installer.Run(false);
                default: Print("Usage: reels.exe status | stop | guide | install | uninstall\n"); return 1;
            }
        }
        catch (Exception e)
        {
            Log.Write("ERROR " + command + ": " + e.Message);
            if (command == "hook") return 0; // a hook must never get in the way of a prompt
            Print(e.Message + "\n");
            return 1;
        }
    }

    public static void Print(string text)
    {
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        using (Stream o = Console.OpenStandardOutput()) o.Write(bytes, 0, bytes.Length);
    }

    static string Str(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) ? (v as string ?? "") : "";
    }

    /// Runs "reels <word> <time>" and returns what to tell the user, or null if it isn't one of ours and should go to Claude.
    static string Command(string word, string time)
    {
        if (time != "") return word == "off" ? OffFor(time) : null;
        switch (word)
        {
            case "help": case "guide":
                Page.Show("guide", "");
                return "The guide is opening. Quick version: \"reels off\", \"reels off 1h\", \"reels on\", \"reels ig\", \"reels x\", \"reels shorts\", \"reels tiktok\", \"reels mix\", \"reels good\", \"reels stats\", \"reels card\".";
            case "card":
                Page.Show("card", Stats.Card());
                return "Your week is on the docket. Save the picture and show someone.";
            case "login":
                string[] pages = Config.Load().sites.Where(Page.IsWeb).Distinct().ToArray();
                if (pages.Length == 0) return "There are no websites in config.json to sign in to.";
                Page.Login(pages);
                return "Your sites are opening in a normal browser window. Sign in once and the reels window will be signed in too.";
            case "stats": return Stats.Text();
            case "reset":
                File.Delete(BrowserWindow.PlaceFile);
                return "Reels will open at the right edge of the screen again.";
            case "mix":
                File.Delete(OnlyFile);
                File.Delete(OffFlag);
                return "Reels ON, all your sites in turn.";
            case "": case "on": case "off":
                if (word == "off" || (word == "" && !IsOff()))
                {
                    File.WriteAllText(OffFlag, "");
                    Client.Send("clear", 500);
                    return "Reels OFF. Type \"reels on\" to bring them back.";
                }
                File.Delete(OffFlag);
                return "Reels ON.";
        }
        Config config = Config.Load();
        if (word == "saved" && !Page.IsWeb(config.saved))
            return "Tell me where your saved reels are first. Add this to config.json, with your own name in it: \"saved\": \"https://www.instagram.com/YOURNAME/saved/\"";
        string site = config.SiteFor(word);
        if (site == null) return null;
        File.WriteAllText(OnlyFile, site);
        File.Delete(OffFlag);
        string what = word == "saved" ? "only your saved reels" : site == Page.Good ? "good-for-you mode: stretches and flash cards" : "only " + Config.Name(site);
        return "Reels ON, " + what + ". Type \"reels mix\" to go back to all of them.";
    }

    /// "1h", "30m", "45 min", "2 hours"
    static string OffFor(string time)
    {
        Match m = Regex.Match(time, @"^(\d+)\s*([mh])");
        int minutes = int.Parse(m.Groups[1].Value) * (m.Groups[2].Value == "h" ? 60 : 1);
        if (minutes == 0) return null;
        DateTime until = DateTime.Now.AddMinutes(minutes);
        File.WriteAllText(OffFlag, until.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
        Client.Send("clear", 500);
        string clock = until.ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();
        return "Reels OFF until " + clock + (until.Date == DateTime.Today ? "" : " on " + until.ToString("ddd d MMM", CultureInfo.InvariantCulture))
            + ". They come back by themselves, or type \"reels on\".";
    }

    static void Hook()
    {
        string raw;
        using (var r = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8)) raw = r.ReadToEnd();
        Dictionary<string, object> input;
        try { input = Json.Deserialize<Dictionary<string, object>>(raw); }
        catch { return; }
        if (input == null) return;

        string session = Str(input, "session_id");
        switch (Str(input, "hook_event_name"))
        {
            case "UserPromptSubmit":
                // VS Code and Cursor put the open file in front of the message, in <ide_...> tags.
                Match m = Regex.Match(Str(input, "prompt").Trim(), @"^(?><(?<tag>ide_\w+)>.*?</\k<tag>>\s*)*reels(?:\s+(?<to>[\w-]+)(?:\s+(?<time>\d{1,3}\s*(?:m|mins?|minutes?|h|hrs?|hours?)))?)?[.!]?$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                string answer = m.Success ? Command(m.Groups["to"].Value.ToLowerInvariant(), m.Groups["time"].Value.ToLowerInvariant()) : null;
                if (answer != null)
                {
                    Print(Json.Serialize(new Dictionary<string, object> { { "decision", "block" }, { "reason", answer } }));
                    return;
                }
                if (session == "" || IsOff()) return;
                long claude = Native.ClaudeInFront(Config.Load().apps);
                if (claude < 0) return;
                Client.SendStarting("start\t" + session + "\t" + claude + "\t" + Str(input, "transcript_path"));
                return;
            case "Stop": Client.Send("done\t" + session + "\tClaude's done", 500); return;
            case "StopFailure": // the turn died on an API error or usage limit, so Stop never fires
                Client.Send("done\t" + session + "\tClaude stopped", 500);
                return;
            case "SessionEnd": Client.Send("done\t" + session, 500); return;
            case "Notification":
                string type = Str(input, "notification_type");
                if (type == "permission_prompt" || type == "elicitation_dialog") Client.Send("wait\t" + session + "\tClaude needs you", 500);
                else if (type == "idle_prompt") Client.Send("done\t" + session + "\tClaude needs you", 500);
                return;
        }
    }
}

static class Log
{
    static readonly object Gate = new object();
    public static void Write(string text)
    {
        lock (Gate)
        {
            try
            {
                string path = Path.Combine(Program.Home, "reels.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 300000) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff") + " " + text + "\r\n");
            }
            catch { }
        }
    }
}

/// The app's own pages, in the pages folder, and the sign-in window.
static class Page
{
    public const string Good = "good"; // stands for pages/good.html wherever a site can go

    static string Address(string name)
    {
        // The exe's own folder, not Home: Home can point somewhere else.
        return new Uri(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pages", name + ".html")).AbsoluteUri;
    }

    public static bool IsWeb(string site)
    {
        Uri uri;
        return Uri.TryCreate(site, UriKind.Absolute, out uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    /// What the browser should open for a site.
    public static string Resolve(string site)
    {
        if (site == Good) return Address(Good);
        if (!IsWeb(site)) throw new InvalidDataException("\"" + site + "\" is not a web address. In config.json it needs its https://");
        return new Uri(site).AbsoluteUri;
    }

    public static void Show(string name, string hash)
    {
        if (Program.Fake) { Log.Write(("PAGE " + name + " " + hash).Trim()); return; }
        Start("--app=\"" + Address(name) + (hash == "" ? "" : "#" + hash) + "\" --window-size=620,920");
    }

    /// A normal window with an address bar, so people can see where they are typing a password.
    public static void Login(string[] sites)
    {
        if (Program.Fake) { Log.Write("LOGIN " + string.Join(" ", sites)); return; }
        Start("--new-window " + string.Join(" ", sites.Select(s => "\"" + new Uri(s).AbsoluteUri + "\"")));
    }

    // UseShellExecute so the browser does not inherit (and hold open) the hook's stdout.
    static void Start(string arguments)
    {
        Process.Start(new ProcessStartInfo(Config.Load().BrowserPath(), arguments) { UseShellExecute = true });
    }
}

/// Adds up reels.log for "reels stats" and "reels card".
static class Stats
{
    class Showing { public DateTime At; public string Site; public double Seconds; public bool ByHand; }

    static List<Showing> Read()
    {
        var all = new List<Showing>();
        Showing open = null;
        string path = Path.Combine(Program.Home, "reels.log");
        if (!File.Exists(path)) return all;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var r = new StreamReader(f, Encoding.UTF8))
        {
            string line;
            while ((line = r.ReadLine()) != null)
            {
                DateTime at;
                int space = line.IndexOf(' ');
                if (space < 0 || !DateTime.TryParse(line.Substring(0, space), CultureInfo.InvariantCulture, DateTimeStyles.None, out at)) continue;
                string what = line.Substring(space + 1);
                if (what.StartsWith("OPEN ")) all.Add(open = new Showing { At = at, Site = Config.Name(what.Substring(5)) });
                else if (what.StartsWith("CLOSE ") && open != null)
                {
                    open.Seconds = Math.Max(0, (at - open.At).TotalSeconds);
                    open.ByHand = what == "CLOSE by hand";
                    open = null;
                }
            }
        }
        return all;
    }

    public static string Text()
    {
        List<Showing> all = Read(), today = all.Where(x => x.At.Date == DateTime.Today).ToList();
        if (all.Count == 0) return "No reels yet.";
        return "Today: " + Times(today.Count) + ", " + Length(today.Sum(x => x.Seconds)) + " of reels, and you shut it yourself " + Times(today.Count(x => x.ByHand))
            + ". Since " + all[0].At.ToString("d MMM", CultureInfo.InvariantCulture) + ": " + Times(all.Count) + ", " + Length(all.Sum(x => x.Seconds)) + ".";
    }

    /// The last 7 days, for the end of card.html's address.
    public static string Card()
    {
        DateTime from = DateTime.Today.AddDays(-6);
        List<Showing> week = Read().Where(x => x.At.Date >= from).ToList();
        var top = week.GroupBy(x => x.Site).OrderByDescending(g => g.Sum(x => x.Seconds)).FirstOrDefault();
        return "opens=" + week.Count + "&seconds=" + (int)week.Sum(x => x.Seconds) + "&hand=" + week.Count(x => x.ByHand)
            + (top == null ? "" : "&top=" + Uri.EscapeDataString(top.Key) + "&topseconds=" + (int)top.Sum(x => x.Seconds))
            + "&from=" + from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "&to=" + DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    static string Times(int n) { return n == 1 ? "once" : n + " times"; }

    static string Length(double seconds)
    {
        if (seconds < 60) return (int)seconds + " sec";
        int minutes = (int)(seconds / 60);
        return minutes < 60 ? minutes + " min" : minutes / 60 + " h " + minutes % 60 + " min";
    }
}

/// Adds or removes the hooks in Claude Code's settings.json and leaves everything else in it alone.
static class Installer
{
    static readonly string[] Events = { "UserPromptSubmit", "Stop", "StopFailure", "SessionEnd", "Notification" };

    public static int Run(bool install)
    {
        string folder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        string path = Path.Combine(folder, "settings.json");
        var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        var settings = new Dictionary<string, object>();
        if (File.Exists(path) && File.ReadAllText(path).Trim() != "")
        {
            try { settings = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path)); }
            catch (Exception e) { return Fail(path + " is not valid JSON, so nothing was changed. " + e.Message); }
        }
        object raw;
        var hooks = new Dictionary<string, object>();
        if (settings.TryGetValue("hooks", out raw) && (hooks = raw as Dictionary<string, object>) == null)
            return Fail("\"hooks\" in " + path + " is not an object, so nothing was changed.");

        // Take out any older copy of ours first, so installing twice is harmless.
        bool hadOurs = false;
        foreach (string name in hooks.Keys.ToList())
        {
            var groups = hooks[name] as ArrayList;
            if (groups == null) continue;
            int before = groups.Count;
            foreach (var g in groups.OfType<Dictionary<string, object>>().ToList())
            {
                object list;
                var entries = g.TryGetValue("hooks", out list) ? list as ArrayList : null;
                if (entries == null) continue;
                var ours = entries.Cast<object>().Where(IsOurs).ToList();
                if (ours.Count == 0) continue;
                hadOurs = true;
                foreach (object h in ours) entries.Remove(h);
                if (entries.Count == 0) groups.Remove(g); // keep the group if the user put a hook of their own in it
            }
            if (groups.Count == 0 && before > 0) hooks.Remove(name);
        }
        if (install)
        {
            string exe = Process.GetCurrentProcess().MainModule.FileName.Replace('\\', '/');
            foreach (string name in Events)
            {
                if (!hooks.ContainsKey(name)) hooks[name] = new ArrayList();
                var groups = hooks[name] as ArrayList;
                if (groups == null) return Fail("hooks." + name + " in " + path + " is not a list, so nothing was changed.");
                groups.Add(new Dictionary<string, object> { { "hooks", new ArrayList { new Dictionary<string, object> {
                    // args makes Claude Code start the exe directly. A plain command line needs Git Bash: PowerShell can't parse it.
                    { "type", "command" }, { "command", exe }, { "args", new ArrayList { "hook" } }, { "timeout", 8 } } } } });
            }
        }
        if (hooks.Count > 0) settings["hooks"] = hooks; else settings.Remove("hooks");

        Directory.CreateDirectory(folder);
        if (File.Exists(path) && !hadOurs) File.Copy(path, path + ".before-reels.bak", true); // never replace a clean backup with a hooked one
        var text = new StringBuilder();
        Pretty(text, settings, "", json);
        string temp = path + ".reels.tmp";
        File.WriteAllText(temp, text + "\n", new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        Program.Print((install ? "Hooks added to " : "Hooks removed from ") + path + "\n");
        return 0;
    }

    static int Fail(string why) { Program.Print(why + "\n"); return 1; }

    static bool IsOurs(object hook)
    {
        var h = hook as Dictionary<string, object>;
        object command;
        if (h == null || !h.TryGetValue("command", out command) || !(command is string)) return false;
        string c = (string)command; // v1.0.0 wrote "...reels.exe" hook, later versions keep "hook" in args
        return c.EndsWith("/reels.exe\" hook") || (h.ContainsKey("args") && c.EndsWith("/reels.exe"));
    }

    static void Pretty(StringBuilder o, object v, string indent, JavaScriptSerializer json)
    {
        var map = v as Dictionary<string, object>;
        var list = v as ArrayList;
        string inner = indent + "  ";
        if (map != null && map.Count > 0)
        {
            o.Append("{\n");
            int i = 0;
            foreach (var p in map)
            {
                o.Append(inner).Append(Quote(p.Key)).Append(": ");
                Pretty(o, p.Value, inner, json);
                o.Append(++i < map.Count ? ",\n" : "\n");
            }
            o.Append(indent).Append("}");
        }
        else if (list != null && list.Count > 0)
        {
            o.Append("[\n");
            for (int i = 0; i < list.Count; i++)
            {
                o.Append(inner);
                Pretty(o, list[i], inner, json);
                o.Append(i + 1 < list.Count ? ",\n" : "\n");
            }
            o.Append(indent).Append("]");
        }
        else if (v is string) o.Append(Quote((string)v));
        else o.Append(json.Serialize(v));
    }

    static string Quote(string s)
    {
        var o = new StringBuilder("\"");
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') o.Append('\\').Append(c);
            else if (c == '\n') o.Append("\\n");
            else if (c == '\r') o.Append("\\r");
            else if (c == '\t') o.Append("\\t");
            else if (c < ' ' || char.IsSurrogate(c)) o.Append("\\u").Append(((int)c).ToString("x4"));
            else o.Append(c);
        }
        return o.Append('"').ToString();
    }
}

static class Client
{
    public static readonly string Name = PipeName();
    static string PipeName()
    {
        using (var sha = SHA256.Create())
        {
            byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(Program.Home.TrimEnd('\\', '/').ToLowerInvariant()));
            return "claude-reels-" + BitConverter.ToString(h, 0, 8).Replace("-", "");
        }
    }

    // NamedPipeClientStream.Connect spins for the whole timeout, so look for the pipe first.
    static bool Exists() { return Native.WaitNamedPipe(@"\\.\pipe\" + Name, 1) || Marshal.GetLastWin32Error() != 2; }

    /// Returns null if no daemon answered. Never waits long, or a stuck daemon would hold up the prompt.
    public static string Send(string message, int timeoutMs)
    {
        if (!Exists()) return null;
        string reply = null;
        var thread = new Thread(() => reply = Ask(message, timeoutMs)) { IsBackground = true };
        thread.Start();
        return thread.Join(timeoutMs + 1500) ? reply : null;
    }

    static string Ask(string message, int timeoutMs)
    {
        try
        {
            using (var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut))
            {
                pipe.Connect(timeoutMs);
                var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                var r = new StreamReader(pipe, Encoding.UTF8);
                w.WriteLine(message.Replace("\r", " ").Replace("\n", " "));
                return r.ReadLine();
            }
        }
        catch (TimeoutException) { return null; }
        catch (IOException) { return null; }
    }

    public static void Stop()
    {
        if (Send("quit", 1000) == null) return;
        var clock = Stopwatch.StartNew(); // a window still loading is closed first, so this can take a moment
        while (Exists() && clock.ElapsedMilliseconds < 10000) Thread.Sleep(50);
        Thread.Sleep(100);
    }

    public static void SendStarting(string message)
    {
        if (Send(message, 500) != null) return;
        // UseShellExecute so the daemon does not inherit (and hold open) the hook's stdout.
        Process.Start(new ProcessStartInfo(Process.GetCurrentProcess().MainModule.FileName, "daemon") {
            UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Program.Home });
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 3000)
        {
            Thread.Sleep(25);
            if (Send(message, 200) != null) return;
        }
        Log.Write("ERROR daemon did not start");
    }
}

class Config
{
    public string[] sites = { "https://www.youtube.com/shorts", "https://www.instagram.com/reels/", "https://x.com/" }; // Shorts first: it plays without an account
    public double delaySeconds = 10;
    public double minShowSeconds = 3;
    public double maxMinutes = 10;
    public double countdownSeconds = 3; // the "Claude's done" bar before it closes, 0 for none
    public bool sound = true;           // the ding that goes with it
    public string saved = "";           // your own saved reels page, for "reels saved"
    public string[] hideWhenRunning = { "obs64", "obs32", "Streamlabs Desktop", "CptHost", "bcastdvr" }; // CptHost is a Zoom share, bcastdvr is Xbox Game Bar
    public int width = 460;
    public string browser = "auto"; // auto, brave, chrome, edge, vivaldi, or a full path to a Chromium browser
    public string[] apps = { // programs Claude Code runs in; reels only open if one of these is in front
        "claude", "WindowsTerminal", "Code", "Code - Insiders", "Cursor", "Windsurf", "wezterm-gui", "alacritty",
        "mintty", "Hyper", "Tabby", "conhost", "powershell", "pwsh", "cmd" };

    static readonly string[,] Browsers = {
        { "brave", @"BraveSoftware\Brave-Browser\Application\brave.exe" },
        { "chrome", @"Google\Chrome\Application\chrome.exe" },
        { "edge", @"Microsoft\Edge\Application\msedge.exe" },
        { "vivaldi", @"Vivaldi\Application\vivaldi.exe" } };

    static string Find(string name)
    {
        for (int i = 0; i < Browsers.GetLength(0); i++)
        {
            if (Browsers[i, 0] != name) continue;
            foreach (string root in new[] { "ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA" })
            {
                string path = Path.Combine(Environment.GetEnvironmentVariable(root) ?? @"C:\", Browsers[i, 1]);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    /// Full path of the browser to use. "auto" is the default browser if it is Chromium-based, else the first one found.
    public string BrowserPath()
    {
        if (File.Exists(browser) && Path.IsPathRooted(browser)) return browser; // a bare name would be looked up in whatever folder Claude is in
        string choice = (browser ?? "auto").ToLowerInvariant();
        if (choice == "auto")
        {
            string id = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice", "ProgId", "") as string ?? "";
            choice = id.StartsWith("Brave") ? "brave" : id.StartsWith("Chrome") ? "chrome" : id.StartsWith("Vivaldi") ? "vivaldi" : "edge";
        }
        string found = Find(choice) ?? Find("edge") ?? Find("chrome") ?? Find("brave") ?? Find("vivaldi");
        if (found == null) throw new FileNotFoundException("no Chromium browser found, set \"browser\" in config.json");
        return found;
    }

    static readonly string[,] Nicknames = { // what people type, the name in the address, where to go if it isn't in "sites"
        { "ig", "instagram", "https://www.instagram.com/reels/" }, { "insta", "instagram", "https://www.instagram.com/reels/" },
        { "instagram", "instagram", "https://www.instagram.com/reels/" }, { "x", "x", "https://x.com/" }, { "twitter", "x", "https://x.com/" },
        { "shorts", "youtube", "https://www.youtube.com/shorts" }, { "yt", "youtube", "https://www.youtube.com/shorts" },
        { "youtube", "youtube", "https://www.youtube.com/shorts" },
        { "tiktok", "tiktok", "https://www.tiktok.com/foryou" }, { "tt", "tiktok", "https://www.tiktok.com/foryou" } };

    /// The name in a web address: "instagram" for https://www.instagram.com/reels/.
    public static string Name(string site)
    {
        Uri uri;
        if (!Uri.TryCreate(site, UriKind.Absolute, out uri)) return site;
        string[] host = uri.Host.Split('.');
        return host.Length > 1 ? host[host.Length - 2] : host[0];
    }

    /// The site someone means by "reels ig", or null if the word isn't a site.
    public string SiteFor(string word)
    {
        if (word == Page.Good) return Page.Good;
        if (word == "saved") return saved;
        string name = word, fallback = null;
        for (int i = 0; i < Nicknames.GetLength(0); i++)
            if (Nicknames[i, 0] == word) { name = Nicknames[i, 1]; fallback = Nicknames[i, 2]; }
        return sites.FirstOrDefault(s => string.Equals(Name(s), name, StringComparison.OrdinalIgnoreCase)) ?? fallback;
    }

    public static Config Load()
    {
        try
        {
            string path = Path.Combine(Program.Home, "config.json");
            if (File.Exists(path))
            {
                var c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(path));
                var normal = new Config();
                if (c != null)
                {
                    c.sites = (c.sites ?? new string[0]).Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
                    if (c.sites.Length == 0) c.sites = normal.sites;
                    c.apps = c.apps ?? normal.apps;
                    c.hideWhenRunning = c.hideWhenRunning ?? normal.hideWhenRunning;
                    return c;
                }
            }
        }
        catch (Exception e) { Log.Write("ERROR config.json, using defaults: " + e.Message); }
        return new Config();
    }
}

class Session
{
    public DateTime Start;
    public string Transcript;
    public long Offset;
    public bool Answered; // waiting for the user, and something has come back since
    public bool Resumed;  // carried on after waiting, so check the user is still there before opening
}

static class Daemon
{
    static readonly object Gate = new object();
    static readonly AutoResetEvent Wake = new AutoResetEvent(false);
    static readonly Dictionary<string, Session> Sessions = new Dictionary<string, Session>(); // chats that are working
    static readonly Dictionary<string, Session> Waiting = new Dictionary<string, Session>();  // chats that need a yes or an answer
    static Config config = Config.Load();
    static string window = "none"; // none, opening, open
    static DateTime since;         // when the current window state began
    static DateTime lastUsed = DateTime.UtcNow;
    static DateTime lastTranscriptCheck;
    static IWindow view;
    static bool quit;
    static string ending = "";                   // what the countdown says, "" for no countdown
    static DateTime closeAt = DateTime.MinValue; // set once the last chat is finished
    static DateTime lastBlockedCheck;
    static bool blocked;

    public static void Run()
    {
        bool mine;
        using (var mutex = new Mutex(true, Client.Name, out mine))
        {
            if (!mine) return;
            if (Program.Fake) view = new FakeWindow(); else view = new BrowserWindow();
            new Thread(Serve) { IsBackground = true }.Start();
            while (true)
            {
                bool busy, waiting;
                lock (Gate)
                {
                    try { Tick(); }
                    catch (Exception e) { Log.Write("ERROR tick: " + e.Message); }
                    if (quit && window != "opening") break; // a window still loading must be closed first
                    busy = Sessions.Count > 0 || window != "none";
                    waiting = Waiting.Count > 0;
                    if (!busy && (DateTime.UtcNow - lastUsed).TotalMinutes > 240) break;
                }
                Wake.WaitOne(busy ? 100 : waiting ? 1000 : 60000);
            }
            Thread.Sleep(50); // let the reply to "quit" go out
        }
    }

    static void Serve()
    {
        // One pipe for the daemon's whole life: recreating it per message leaves a gap where a "done" gets lost.
        using (var pipe = new NamedPipeServerStream(Client.Name, PipeDirection.InOut, 1))
        {
            while (true)
            {
                try
                {
                    pipe.WaitForConnection();
                    var r = new StreamReader(pipe, Encoding.UTF8);
                    var w = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                    string line = r.ReadLine();
                    if (line != null)
                    {
                        string reply;
                        lock (Gate) reply = Handle(line.Split('\t'));
                        w.WriteLine(reply);
                        pipe.WaitForPipeDrain();
                    }
                }
                catch (IOException) { }
                catch (Exception e) { Log.Write("ERROR pipe: " + e.Message); Thread.Sleep(100); }
                try { pipe.Disconnect(); } catch { }
                Wake.Set();
            }
        }
    }

    static string Handle(string[] m)
    {
        if (m[0] == "status")
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
                { "running", true }, { "off", Program.IsOff() }, { "window", window }, { "sessions", Sessions.Count } });
        lastUsed = DateTime.UtcNow;
        switch (m[0])
        {
            case "start":
                quit = false;
                config = Config.Load();
                var s = new Session { Start = DateTime.UtcNow, Transcript = m.Length > 3 ? m[3] : "" };
                try { if (s.Transcript != "") s.Offset = new FileInfo(s.Transcript).Length; } catch { }
                Sessions[m[1]] = s;
                Waiting.Remove(m[1]);
                view.Claude = new IntPtr(long.Parse(m[2]));
                break;
            case "done":
                Waiting.Remove(m[1]);
                if (Sessions.Remove(m[1])) ending = m.Length > 2 ? m[2] : "";
                break;
            case "wait":
                Session w;
                if (Sessions.TryGetValue(m[1], out w)) { Sessions.Remove(m[1]); ending = m[2]; }
                else if (!Waiting.TryGetValue(m[1], out w)) break; // already waiting: start again from this question
                News(w); // skip what was written before the question
                w.Answered = false;
                if (w.Transcript != "") Waiting[m[1]] = w;
                break;
            case "clear": Forget(); if (window == "open") Close("switched off"); break;
            case "quit": Forget(); if (window == "open") Close("stopped"); quit = true; break;
        }
        return "ok";
    }

    static void Forget() { Sessions.Clear(); Waiting.Clear(); }

    static void Tick()
    {
        DateTime now = DateTime.UtcNow;
        double max = config.maxMinutes * 60;

        if ((now - lastTranscriptCheck).TotalSeconds >= 1)
        {
            lastTranscriptCheck = now;
            foreach (var p in Sessions.ToList())
                if (Interrupted(News(p.Value))) { Sessions.Remove(p.Key); ending = ""; }
            foreach (var p in Waiting.ToList())
            {
                string news = News(p.Value);
                if (Interrupted(news)) Waiting.Remove(p.Key);
                else if (CarriedOn(p.Value, news)) { Waiting.Remove(p.Key); Sessions[p.Key] = p.Value; }
            }
        }

        if ((Sessions.Count > 0 || window != "none") && (now - lastBlockedCheck).TotalSeconds >= 1)
        {
            lastBlockedCheck = now;
            blocked = view.Blocked(config);
        }

        if (window == "opening")
        {
            if (view.Found()) { window = "open"; since = now; closeAt = DateTime.MinValue; }
            else if ((now - since).TotalSeconds > 60) // long, so a slow browser start is not left orphaned
            {
                Log.Write("ERROR the window never showed up");
                window = "none";
                Forget();
            }
        }
        if (window == "open")
        {
            double shown = (now - since).TotalSeconds;
            if (quit) Close("stopped");
            else if (view.ClosedByUser())
            {
                Log.Write("CLOSE by hand");
                view.CancelCountdown();
                window = "none";
                Forget(); // stay closed until a new prompt
            }
            else if (blocked) { Forget(); Close("hidden"); }
            else if (shown >= max) { Forget(); Close("time limit"); }
            else if (Sessions.Count > 0)
            {
                if (closeAt != DateTime.MinValue) { closeAt = DateTime.MinValue; view.CancelCountdown(); }
            }
            else
            {
                if (closeAt == DateTime.MinValue)
                {
                    double wait = ending == "" ? 0 : Math.Max(0, Math.Min(config.countdownSeconds, 60));
                    closeAt = now.AddSeconds(Math.Max(wait, config.minShowSeconds - shown));
                    if (wait > 0) view.Countdown(ending, closeAt, config.sound);
                }
                if (now >= closeAt) Close("all done");
            }
        }
        else if (window == "none")
        {
            if (!blocked && Sessions.Values.Any(s => (now - s.Start).TotalSeconds >= config.delaySeconds && StillThere(s)))
            {
                ending = "";
                string site = NextSite();
                Log.Write("OPEN " + site);
                try { view.Open(site, config); }
                catch { Forget(); throw; } // don't retry until the next prompt
                window = "opening";
                since = DateTime.UtcNow;
            }
        }
    }

    static void Close(string reason)
    {
        Log.Write("CLOSE " + reason);
        view.Close();
        window = "none";
    }

    static string NextSite()
    {
        try
        {
            string only = File.Exists(Program.OnlyFile) ? File.ReadAllText(Program.OnlyFile).Trim() : "";
            if (only != "") return only;
        }
        catch { }
        string path = Path.Combine(Program.Home, "next.txt");
        int i = 0;
        try { int.TryParse(File.ReadAllText(path), out i); } catch { }
        i = Math.Abs(i) % config.sites.Length;
        try { File.WriteAllText(path, ((i + 1) % config.sites.Length).ToString()); } catch { }
        return config.sites[i];
    }

    // Pressing stop in Claude fires no Stop hook, but it does write this line to the transcript.
    static bool Interrupted(string news) { return news.Contains("\"text\":\"[Request interrupted by user"); }

    // No hook says "they clicked yes" either. But the answer lands in the transcript, and Claude only
    // writes again once every answer is in, so one after the other means it's working again.
    static bool CarriedOn(Session s, string news)
    {
        int from = 0;
        if (!s.Answered)
        {
            from = news.IndexOf("\"type\":\"tool_result\"");
            if (from < 0) return false;
            s.Answered = true;
            s.Start = DateTime.UtcNow;
        }
        if (news.IndexOf("\"type\":\"assistant\"", from) < 0) return false;
        s.Resumed = true;
        return true;
    }

    // A prompt was typed by someone at the PC. A yes may have come from their phone.
    static bool StillThere(Session s)
    {
        if (!s.Resumed) return true;
        long claude = Native.ClaudeInFront(config.apps);
        if (claude < 0) return false;
        view.Claude = new IntPtr(claude);
        return true;
    }

    /// Whole lines added to the chat's transcript since last time.
    static string News(Session s)
    {
        if (s.Transcript == "") return "";
        try
        {
            using (var f = new FileStream(s.Transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (f.Length <= s.Offset) return "";
                f.Seek(s.Offset, SeekOrigin.Begin);
                var buffer = new byte[Math.Min(f.Length - s.Offset, 4000000)];
                int n = f.Read(buffer, 0, buffer.Length);
                // Only move past whole lines, so a half-written line is read again next time.
                int end = Array.LastIndexOf(buffer, (byte)10, n - 1) + 1;
                if (end == 0) { if (n == 4000000) s.Offset += n; return ""; }
                s.Offset += end;
                return Encoding.UTF8.GetString(buffer, 0, end);
            }
        }
        catch { return ""; }
    }
}

interface IWindow
{
    IntPtr Claude { get; set; }
    void Open(string site, Config config);
    bool Found();
    bool ClosedByUser();
    void Close();
    /// Recording or gaming, so this is no time for a window full of reels.
    bool Blocked(Config config);
    void Countdown(string text, DateTime end, bool sound);
    void CancelCountdown();
}

class FakeWindow : IWindow
{
    public IntPtr Claude { get; set; }
    public void Open(string site, Config config) { counting = false; }
    public bool Found() { return true; }
    public bool ClosedByUser()
    {
        string p = Path.Combine(Program.Home, "closed-by-user");
        if (!File.Exists(p)) return false;
        File.Delete(p);
        return true;
    }
    public void Close() { }
    public bool Blocked(Config config) { return File.Exists(Path.Combine(Program.Home, "blocked")); }
    bool counting;
    public void Countdown(string text, DateTime end, bool sound) { counting = true; Log.Write("COUNTDOWN " + text); }
    public void CancelCountdown() { if (counting) Log.Write("COUNTDOWN cancelled"); counting = false; }
}

class BrowserWindow : IWindow
{
    public IntPtr Claude { get; set; }
    IntPtr hwnd, previous;
    uint pid;
    string process;
    int width;
    HashSet<IntPtr> before;
    string siteName;
    DateTime opened, found;
    // Where the user last dragged it to, as "left top right bottom" in screen pixels.
    public static string PlaceFile { get { return Path.Combine(Program.Home, "place.txt"); } }
    Native.RECT settled;
    bool isSettled;
    string place;
    Bar bar;
    DateTime fullSince = DateTime.MaxValue;

    public void Open(string site, Config config)
    {
        string exe = config.BrowserPath(), address = Page.Resolve(site);
        process = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
        width = config.width;
        opened = DateTime.UtcNow;
        siteName = Config.Name(site);
        isSettled = false;
        place = null;
        before = new HashSet<IntPtr>(Native.Windows());
        previous = Native.GetForegroundWindow();
        hwnd = IntPtr.Zero;
        Native.RECT r = Target(width);
        // --app opens in the normal, logged-in profile but without tabs or an address bar.
        Process.Start(new ProcessStartInfo(exe, string.Format(
            "--app=\"{0}\" --window-position={1},{2} --window-size={3},{4}",
            address, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)) { UseShellExecute = false });
    }

    public bool Found()
    {
        foreach (IntPtr h in Native.Windows())
        {
            if (before.Contains(h) || Native.ClassName(h) != "Chrome_WidgetWin_1") continue;
            string title = Native.Title(h);
            // Normal browser windows end in the browser's name; app windows don't. Never grab one of the user's own.
            // (Edge hides a zero-width space in its name, hence the \W+.)
            if (title == "" || title.StartsWith("While It Cooks") || Regex.IsMatch(title, @"- (Brave|Google Chrome|Chromium|Vivaldi|Microsoft\W+Edge)")) continue;
            if (Native.IsToolWindow(h) || Regex.IsMatch(title, "^picture.in.picture$", RegexOptions.IgnoreCase)) continue;
            // Prefer a title naming the site; accept another one only if nothing better shows up.
            if (title.IndexOf(siteName, StringComparison.OrdinalIgnoreCase) < 0 && (DateTime.UtcNow - opened).TotalSeconds < 5) continue;
            uint owner;
            if (Native.ProcessName(h, out owner) != process) continue;
            hwnd = h;
            pid = owner;
            found = DateTime.UtcNow;
            Native.RECT r = Target(width);
            // Twice: crossing to a screen with different scaling makes the browser resize itself once.
            for (int i = 0; i < 2; i++)
                Native.SetWindowPos(h, new IntPtr(-1), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, 0x0010 | 0x0040 | 0x4000); // no activate, show, async
            // Hand focus back so typing elsewhere is not interrupted. The mouse wheel still scrolls it.
            if (Native.GetForegroundWindow() == h) Native.Focus(previous);
            return true;
        }
        return false;
    }

    bool Alive()
    {
        uint owner;
        if (!Native.IsWindow(hwnd)) return false;
        Native.GetWindowThreadProcessId(hwnd, out owner);
        return owner == pid; // window handles get reused
    }

    public bool ClosedByUser()
    {
        if (Alive()) { Watch(); return false; }
        SavePlace();
        return true;
    }

    // The browser nudges its own window while it loads, so only a move after the first two seconds counts as the user's.
    void Watch()
    {
        Native.RECT r;
        if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd) || !Native.GetWindowRect(hwnd, out r)) return;
        if (!isSettled)
        {
            if ((DateTime.UtcNow - found).TotalSeconds < 2) return;
            settled = r;
            isSettled = true;
        }
        if (place == null && r.Left == settled.Left && r.Top == settled.Top && r.Right == settled.Right && r.Bottom == settled.Bottom) return;
        place = r.Left + " " + r.Top + " " + r.Right + " " + r.Bottom;
    }

    void SavePlace()
    {
        if (place == null) return;
        try { File.WriteAllText(PlaceFile, place); }
        catch (Exception e) { Log.Write("ERROR place.txt: " + e.Message); }
    }

    /// False if it was never moved, or if that screen isn't there any more.
    static bool Remembered(out Native.RECT r)
    {
        r = new Native.RECT();
        try
        {
            if (!File.Exists(PlaceFile)) return false;
            int[] n = File.ReadAllText(PlaceFile).Trim().Split(' ').Select(int.Parse).ToArray();
            if (n.Length != 4 || n[2] - n[0] < 200 || n[3] - n[1] < 200) return false;
            r = new Native.RECT { Left = n[0], Top = n[1], Right = n[2], Bottom = n[3] };
            // The middle of the title bar has to be on a screen, or it couldn't be dragged back.
            return Native.MonitorFromPoint(new Native.POINT { X = (r.Left + r.Right) / 2, Y = r.Top + 15 }, 0) != IntPtr.Zero;
        }
        catch { return false; }
    }

    public bool Blocked(Config config)
    {
        foreach (string name in config.hideWhenRunning)
        {
            Process[] running = Process.GetProcessesByName(name);
            foreach (Process p in running) p.Dispose();
            if (running.Length > 0) return true;
        }
        // Alt+Tab and screenshot tools cover the screen for a moment too, so an open window waits 3 seconds before it goes.
        if (!Native.FullScreen(config.apps, hwnd)) { fullSince = DateTime.MaxValue; return false; }
        if (fullSince == DateTime.MaxValue) fullSince = DateTime.UtcNow;
        return !Alive() || (DateTime.UtcNow - fullSince).TotalSeconds >= 3;
    }

    public void Countdown(string text, DateTime end, bool sound)
    {
        Native.RECT r;
        CancelCountdown();
        if (Alive() && !Native.IsIconic(hwnd) && Native.GetWindowRect(hwnd, out r)) bar = Bar.Show(text, end, sound, r);
    }

    public void CancelCountdown()
    {
        if (bar != null) bar.Finish();
        bar = null;
    }

    public void Close()
    {
        CancelCountdown();
        if (!Alive()) return;
        SavePlace();
        bool focused = Native.GetForegroundWindow() == hwnd;
        Native.PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
        if (focused) Native.Focus(Claude);
    }

    // Where the user left it, else the right-hand edge of the screen Claude is on.
    Native.RECT Target(int logicalWidth)
    {
        Native.RECT left;
        if (Remembered(out left)) return left;
        IntPtr monitor = Native.MonitorFromWindow(Claude, 2);
        var info = new Native.MONITORINFO { Size = Marshal.SizeOf(typeof(Native.MONITORINFO)) };
        Native.GetMonitorInfo(monitor, ref info);
        uint dx = 96, dy;
        try { Native.GetDpiForMonitor(monitor, 0, out dx, out dy); } catch { }
        Native.RECT r = info.Work;
        r.Left = Math.Max(r.Left, r.Right - (int)(logicalWidth * dx / 96.0));
        return r;
    }
}

/// The "Claude's done, closing in 3" bar across the reels window. Never takes focus.
class Bar : Form
{
    readonly string text;
    readonly DateTime end;
    readonly Label label = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { CreateParams p = base.CreateParams; p.ExStyle |= 0x08000000 | 0x80 | 0x8; return p; } // no activate, not in Alt+Tab, on top
    }

    Bar(string text, DateTime end, Native.RECT over)
    {
        this.text = text;
        this.end = end;
        int width = over.Right - over.Left, height = Math.Max(48, width / 8);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = new Rectangle(over.Left, over.Bottom - height, width, height); // the bottom, so the X stays free
        BackColor = Color.FromArgb(20, 20, 20);
        label.ForeColor = Color.White;
        label.Font = new Font("Segoe UI", height * 0.34f, FontStyle.Bold, GraphicsUnit.Pixel);
        Controls.Add(label);
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (o, e) => Count();
        timer.Start();
        Count();
    }

    void Count()
    {
        int left = (int)Math.Ceiling((end - DateTime.UtcNow).TotalSeconds);
        if (left < -5) { Close(); return; } // in case nobody finishes it
        label.Text = text + ", closing in " + Math.Max(left, 1);
        if (IsHandleCreated) Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // stay above the reels window
    }

    public static Bar Show(string text, DateTime end, bool sound, Native.RECT over)
    {
        Bar bar = null;
        var ready = new ManualResetEvent(false);
        var thread = new Thread(() => {
            try
            {
                bar = new Bar(text, end, over);
                bar.Shown += (o, e) => ready.Set();
                if (sound) Ding();
                Application.Run(bar);
            }
            catch (Exception e) { Log.Write("ERROR countdown: " + e.Message); }
            finally { ready.Set(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.WaitOne(2000);
        return bar;
    }

    public void Finish() { try { BeginInvoke(new Action(Close)); } catch (InvalidOperationException) { } } // already gone

    /// An oven timer: one bell note, made here so there is no sound file to ship.
    static void Ding()
    {
        const int rate = 44100, count = rate * 12 / 10;
        var wav = new MemoryStream();
        var w = new BinaryWriter(wav);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count * 2);
        for (int i = 0; i < count; i++)
        {
            double t = (double)i / rate, turn = 2 * Math.PI * 2093 * t;
            double bell = Math.Sin(turn) * Math.Exp(-4 * t) + 0.4 * Math.Sin(turn * 2.76) * Math.Exp(-9 * t) + 0.2 * Math.Sin(turn * 5.4) * Math.Exp(-16 * t);
            w.Write((short)(bell * Math.Min(1, t * 500) * 7000));
        }
        wav.Position = 0;
        new System.Media.SoundPlayer(wav).Play(); // plays on its own thread
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int Size; public RECT Monitor; public RECT Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint Size; public uint Time; }
    delegate bool EnumProc(IntPtr h, IntPtr l);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    public static bool IsToolWindow(IntPtr h) { return (GetWindowLong(h, -20) & 0x80) != 0; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
    [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO i);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr m, int type, out uint x, out uint y);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool WaitNamedPipe(string name, uint ms);

    static Native() { try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { } }

    public static List<IntPtr> Windows()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => { if (IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static string Title(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
    public static string ClassName(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }

    public static string ProcessName(IntPtr h, out uint pid)
    {
        GetWindowThreadProcessId(h, out pid);
        try { using (Process p = Process.GetProcessById((int)pid)) return p.ProcessName.ToLowerInvariant(); }
        catch { return ""; }
    }

    public static void Focus(IntPtr h)
    {
        if (!IsWindow(h)) return;
        uint ignore, me = GetCurrentThreadId(), front = GetWindowThreadProcessId(GetForegroundWindow(), out ignore);
        bool attached = front != 0 && front != me && AttachThreadInput(me, front, true);
        SetForegroundWindow(h);
        if (attached) AttachThreadInput(me, front, false);
    }

    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();

    /// A full-screen game, presentation or video in front. Claude itself full screen doesn't count, nor does the reels window.
    public static bool FullScreen(string[] apps, IntPtr reels)
    {
        int state;
        if (SHQueryUserNotificationState(out state) == 0 && (state == 3 || state == 4)) return true; // full-screen Direct3D, presentation mode
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero || h == reels || h == GetShellWindow() || ClassName(h) == "WorkerW") return false;
        if ((GetWindowLong(h, -16) & 0xC00000) == 0xC00000) return false; // has a title bar, so it's only maximised
        RECT r;
        var info = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };
        if (!GetWindowRect(h, out r) || !GetMonitorInfo(MonitorFromWindow(h, 2), ref info)) return false;
        if (r.Left > info.Monitor.Left || r.Top > info.Monitor.Top || r.Right < info.Monitor.Right || r.Bottom < info.Monitor.Bottom) return false;
        uint pid;
        string name = ProcessName(h, out pid);
        if (name == "explorer" || name == "snippingtool") return false; // Win+Tab, Win+Shift+S
        return !apps.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    }

    static bool IsClaude(IntPtr h) { uint pid; return ProcessName(h, out pid) == "claude"; }

    /// Claude's window if it is in front and the PC was touched in the last 30 seconds, else -1.
    /// Keeps scheduled jobs and prompts sent from the phone from opening reels.
    public static long ClaudeInFront(string[] apps)
    {
        string pretend = Environment.GetEnvironmentVariable("REELS_PRESENT"); // tests only
        if (Program.Fake) return pretend == "1" ? 0 : -1;
        uint pid;
        if (pretend == "1") return Windows().FirstOrDefault(w => Title(w) != "" && IsClaude(w)).ToInt64();
        var i = new LASTINPUTINFO { Size = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
        if (!GetLastInputInfo(ref i) || unchecked((uint)Environment.TickCount - i.Time) > 30000) return -1;
        IntPtr h = GetForegroundWindow();
        string front = ProcessName(h, out pid);
        return apps.Any(a => string.Equals(a, front, StringComparison.OrdinalIgnoreCase)) ? h.ToInt64() : -1;
    }
}
