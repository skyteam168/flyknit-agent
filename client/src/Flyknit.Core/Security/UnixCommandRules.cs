using System.Text.RegularExpressions;

namespace Flyknit.Core.Security;

/// <summary>
/// Mac（zsh / bash）命令的副作用分级。只在 Unix 写法下用（<see cref="CommandAnalyzer.UnixDialect"/>），
/// Windows 上 PowerShell / cmd 的判定一条都不受影响。
///
/// 原则和 Windows 一样：只读的自动跑；写文件不毁数据的算 Write；删除、覆盖、改系统设置、装卸软件、
/// 以管理员身份（sudo）运行的一律 Destructive（永远逐次确认、不能记成规则）；认不出的 Unknown 保守确认。
/// </summary>
internal static class UnixCommandRules
{
    private static readonly HashSet<string> ReadVerbs = new(StringComparer.Ordinal)
    {
        "ls", "cat", "head", "tail", "less", "more", "grep", "egrep", "fgrep", "rg", "wc", "du", "df", "stat", "file",
        "realpath", "readlink", "basename", "dirname", "pwd", "cd", "pushd", "popd", "echo", "printf", "date", "cal",
        "whoami", "id", "groups", "hostname", "uname", "sw_vers", "system_profiler", "uptime", "which", "whereis", "type",
        "printenv", "env", "ps", "lsof", "netstat", "ping", "traceroute", "nslookup", "dig", "host",
        "mdfind", "mdls", "diff", "cmp", "comm", "sort", "uniq", "cut", "tr", "column", "nl", "od", "xxd", "hexdump",
        "strings", "md5", "md5sum", "shasum", "sha1sum", "sha256sum", "cksum", "otool", "vm_stat", "ioreg", "sysctl",
        "test", "[", "true", "false", "sleep", "arch", "locale", "nproc", "seq", "tree", "pbpaste", "w", "who", "last",
        "export", "unset", "jq", "kextstat", "sw_vers", "man", "help", "history", "alias", "getconf", "tput", "clear",
    };

    /// <summary>默认算高危，只有这里列的子命令 / 参数是查询。</summary>
    private static readonly Dictionary<string, string[]> DestructiveUnlessRead = new(StringComparer.Ordinal)
    {
        ["launchctl"] = new[] { "list", "print", "print-disabled", "print-cache", "blame", "version", "help", "procinfo", "dumpstate", "managerpid", "manageruid", "managername" },
        ["diskutil"] = new[] { "list", "info", "information", "activity", "listfilesystems", "apfs list", "apfs listcryptousers", "apfs listsnapshots", "cs list" },
        ["defaults"] = new[] { "read", "read-type", "domains", "find", "help" },
        ["networksetup"] = new[] { "-get", "-list", "-print", "-show", "-help", "-version" },
        ["systemsetup"] = new[] { "-get", "-help", "-print" },
        ["scutil"] = new[] { "--get", "--dns", "--proxy", "--nwi", "-r" },
        ["pmset"] = new[] { "-g" },
        ["softwareupdate"] = new[] { "-l", "--list", "--history", "--list-full-installers" },
        ["pkgutil"] = new[] { "--pkgs", "--pkg-info", "--files", "--pkgs-plist", "--pkg-info-plist", "--file-info", "--export-plist", "--check-signature" },
        ["crontab"] = new[] { "-l" },
        ["tmutil"] = new[] { "listbackups", "status", "destinationinfo", "latestbackup", "version", "listlocalsnapshots", "isexcluded", "machinedirectory" },
        ["xattr"] = new[] { "-l", "-p" },
        ["log"] = new[] { "show", "stream", "help", "stats" },
        ["dscl"] = new[] { "-read", "-list", "-search", "-readall", "-readpl" },
        ["nvram"] = new[] { "-p", "-x" },
        ["security"] = new[] { "find-certificate", "list-keychains", "default-keychain", "show-keychain-info", "verify-cert", "dump-trust-settings" },
        ["profiles"] = new[] { "list", "show", "status", "-L", "-P" },
        ["brew"] = new[] { "list", "ls", "info", "search", "doctor", "config", "outdated", "deps", "uses", "desc", "home", "--version", "--prefix", "--cellar", "--cache", "--repository", "leaves", "commands", "help", "tap-info", "shellenv" },
        ["port"] = new[] { "installed", "list", "info", "search", "outdated", "deps", "contents", "version", "help" },
        ["mas"] = new[] { "list", "search", "info", "outdated", "version", "account" },
        ["csrutil"] = new[] { "status", "authenticated-root status" },
        ["fdesetup"] = new[] { "status", "list", "isactive", "hasinstitutionalrecoverykey", "haspersonalrecoverykey", "supportsauthrestart", "showdeferralinfo" },
        ["spctl"] = new[] { "--status", "-a", "--assess", "--list" },
        ["codesign"] = new[] { "-d", "--display", "-v", "--verify" },
    };

    /// <summary>一律高危：删除覆盖、进程、权限、账号、磁盘、关机、装卸软件。</summary>
    private static readonly HashSet<string> DestructiveVerbs = new(StringComparer.Ordinal)
    {
        "rm", "rmdir", "unlink", "shred", "srm", "mv", "dd", "truncate", "kill", "killall", "pkill",
        "chmod", "chown", "chgrp", "chflags", "chattr", "setfacl", "mount", "umount", "mkfs", "newfs_apfs", "newfs_hfs", "fdisk", "gpt",
        "shutdown", "reboot", "halt", "sysadminctl", "dseditgroup", "createhomedir", "passwd", "chpass", "useradd", "userdel", "usermod",
        "installer", "kextload", "kextunload", "kmutil", "bless", "asr", "hdiutil", "sudoedit", "visudo",
        "pfctl", "route", "arp", "tccutil",
    };

    private static readonly HashSet<string> WriteVerbs = new(StringComparer.Ordinal)
    {
        "mkdir", "touch", "cp", "ditto", "tee", "tar", "zip", "unzip", "gzip", "gunzip", "bzip2", "xz", "7z", "curl", "wget",
        "ln", "rsync", "make", "cmake", "pbcopy", "say", "screencapture", "sips", "textutil", "mktemp",
    };

    /// <summary>把后面的整条命令换个方式跑的前缀：去掉它，按真正要跑的那条判。</summary>
    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal)
    {
        "nohup", "time", "nice", "caffeinate", "command", "exec", "builtin", "timeout", "gtimeout", "stdbuf", "xargs", "env", "noglob",
    };

    /// <summary>以管理员（root）或别的账号身份执行：不管里面是什么，都按高危确认。</summary>
    private static readonly HashSet<string> Elevators = new(StringComparer.Ordinal) { "sudo", "doas", "su", "pkexec" };

    public static readonly HashSet<string> Interpreters = new(StringComparer.Ordinal)
    {
        "sh", "bash", "zsh", "dash", "ksh", "csh", "tcsh", "fish", "python", "python2", "python3", "node", "deno", "bun",
        "perl", "ruby", "php", "lua", "swift", "osascript", "awk", "gawk", "nawk", "tclsh", "Rscript", "java", "source", ".",
        "eval", "jshell", "irb",
    };

    private static readonly Regex Assignment = new(@"^[A-Za-z_][A-Za-z0-9_]*=(?:""[^""$`]*""|'[^']*'|[^\s""'$`]*)$", RegexOptions.Compiled);

    /// <summary>Unix 写法才有的动态执行：反引号、eval、进程替换、管道给各种解释器。</summary>
    public static readonly (Regex Pattern, string Reason)[] Indirections =
    {
        (new Regex(@"`[^`]+`", RegexOptions.Compiled), "命令里有反引号命令替换，实际执行的内容要运行时才知道"),
        (new Regex(@"(?:^|[;&|\n(]\s*)eval\b", RegexOptions.Compiled), "命令里有 eval，会把文本当命令执行"),
        (new Regex(@"[<>]\(", RegexOptions.Compiled), "命令里有进程替换 <( )，实际执行的内容要运行时才知道"),
        (new Regex(@"\|\s*(?:sudo\s+)?(?:sh|bash|zsh|dash|ksh|fish|python[23]?|perl|ruby|node|php|osascript|source)\b", RegexOptions.Compiled), "命令把输出管道给了解释器执行"),
        (new Regex(@"(?:^|[;&|\n]\s*)(?:source|\.)\s+<\(", RegexOptions.Compiled), "命令会执行下载或生成的脚本"),
    };

    /// <summary>
    /// 一段命令的定级。<paramref name="tokens"/> 已按空白和引号拆好，第一项是程序名。
    /// 返回 Unknown 且原因为空：这里不认识，交回通用规则（npm、pip、dotnet 这些两边一样的），<c>Start</c> 是真正程序名所在的下标。
    /// </summary>
    public static (string Exe, CommandEffect Effect, string Reason, int Start) Classify(IReadOnlyList<string> tokens, bool redirects)
    {
        var i = 0;
        // 前置的变量赋值：FOO=1 BAR=2 npm test
        while (i < tokens.Count && Assignment.IsMatch(tokens[i]))
        {
            i++;
        }
        if (i >= tokens.Count)
        {
            return ("", CommandEffect.Read, "只是设置这次命令用的变量", i);
        }

        var elevated = false;
        var guard = 0;
        while (i < tokens.Count && guard++ < 8)
        {
            var w = Name(tokens[i]);
            if (Elevators.Contains(w))
            {
                elevated = true;
                i = SkipOptions(tokens, i + 1, w);
                continue;
            }
            // command -v / type：只是查程序在哪
            if (w == "command" && i + 1 < tokens.Count && tokens[i + 1] is "-v" or "-V")
            {
                return ("command", redirects ? CommandEffect.Write : CommandEffect.Read, "command -v 只是查询程序位置", i);
            }
            if (Wrappers.Contains(w))
            {
                i = SkipOptions(tokens, i + 1, w);
                while (i < tokens.Count && Assignment.IsMatch(tokens[i]))
                {
                    i++; // env FOO=1 cmd
                }
                continue;
            }
            break;
        }
        if (i >= tokens.Count)
        {
            return elevated
                ? ("sudo", CommandEffect.Destructive, "以管理员（root）身份运行", i)
                : ("", CommandEffect.Read, "没有要执行的程序", i);
        }

        var exe = Name(tokens[i]);
        var args = tokens.Skip(i + 1).ToList();
        var (effect, reason) = ClassifyProgram(exe, args, redirects);
        if (elevated)
        {
            return (exe, CommandEffect.Destructive, reason.Length > 0 ? $"以管理员（root）身份运行：{reason}" : $"以管理员（root）身份运行 {exe}", i);
        }
        return (exe, effect, reason, i);
    }

    private static (CommandEffect, string) ClassifyProgram(string exe, List<string> args, bool redirects)
    {
        var first = args.Count > 0 ? args[0] : "";
        var joined = string.Join(' ', args);
        CommandEffect ReadOrWrite() => redirects ? CommandEffect.Write : CommandEffect.Read;

        if (exe is "git" or "gh")
        {
            var (e, r) = exe == "git" ? DevCommandRules.Git(args) : DevCommandRules.Gh(args);
            return (redirects && e == CommandEffect.Read ? CommandEffect.Write : e, r);
        }
        if (Interpreters.Contains(exe))
        {
            // python3 --version / node -v 只是查版本
            if (args.Count == 1 && first is "--version" or "-V" or "-v" or "-version")
            {
                return (ReadOrWrite(), $"{exe} {first} 只是查询版本");
            }
            if (exe == "osascript" && args.Contains("-e"))
            {
                return (CommandEffect.Destructive, "osascript -e 能控制其他程序、改系统设置");
            }
            return (CommandEffect.Unknown, $"{exe} 执行的是脚本内容，无法事先判断会做什么");
        }

        switch (exe)
        {
            case "find":
                if (args.Any(a => a is "-delete" or "-exec" or "-execdir" or "-ok" or "-okdir"))
                {
                    return (CommandEffect.Destructive, "find 带 -delete / -exec 会对找到的每个文件执行操作");
                }
                if (args.Any(a => a.StartsWith("-fprint", StringComparison.Ordinal) || a == "-fls"))
                {
                    return (CommandEffect.Write, "find 会把结果写进文件");
                }
                return (ReadOrWrite(), "find 只是查找");
            case "sed":
            case "gsed":
                if (args.Any(a => Regex.IsMatch(a, "^-[A-Za-z]*i") || a.StartsWith("--in-place", StringComparison.Ordinal)))
                {
                    return (CommandEffect.Destructive, "sed -i 会直接改原文件");
                }
                return (ReadOrWrite(), "sed 只是输出处理结果");
            case "sysctl":
                return args.Any(a => a == "-w" || a.Contains('='))
                    ? (CommandEffect.Destructive, "sysctl -w 会改系统内核参数")
                    : (ReadOrWrite(), "sysctl 只是查询");
            case "rsync":
                return args.Any(a => a.StartsWith("--delete", StringComparison.Ordinal) || a == "--remove-source-files")
                    ? (CommandEffect.Destructive, "rsync --delete 会删除目标里多出来的文件")
                    : (CommandEffect.Write, "rsync 会复制文件");
            case "ln":
            case "cp":
                // -f 强制覆盖已有文件；cp 不带 -n 也会覆盖，但和 Windows 的 copy 一样按写入算
                return args.Any(a => a == "--force" || a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('f'))
                    ? (CommandEffect.Destructive, $"{exe} -f 会强制覆盖已有文件")
                    : (CommandEffect.Write, $"{exe} 会生成文件");
            case "open":
                return (CommandEffect.Unknown, "open 会用别的程序打开文件或网址，打开以后做什么看不出来");
            case "npm" or "pnpm" or "yarn" or "pip" or "pip3" or "dotnet" or "docker":
                return (CommandEffect.Unknown, "");// 交回通用规则
        }

        if (DestructiveUnlessRead.TryGetValue(exe, out var reads))
        {
            // 子命令是词（defaults read、launchctl list）的看第一个参数；是开关（crontab -l、scutil --get）的看第一个开关：
            // crontab -r -l 的第一个开关是 -r（删掉全部定时任务），不能因为后面带了 -l 就当查询
            var firstFlag = args.FirstOrDefault(a => a.StartsWith('-')) ?? "";
            foreach (var r in reads)
            {
                var match = r.Contains(' ')
                    ? joined.StartsWith(r, StringComparison.Ordinal)
                    : r.StartsWith('-')
                        ? firstFlag.StartsWith(r, StringComparison.Ordinal)
                        : first == r;
                if (match)
                {
                    return (ReadOrWrite(), $"{exe} {r} 只是查询");
                }
            }
            return (CommandEffect.Destructive, first.Length > 0
                ? $"{exe} {first} 会改系统设置、装卸软件或改动磁盘"
                : $"{exe} 会改系统设置、装卸软件或改动磁盘");
        }
        if (DestructiveVerbs.Contains(exe))
        {
            return (CommandEffect.Destructive, $"{exe} 会删除、覆盖数据或改变系统设置");
        }
        if (exe == "ifconfig")
        {
            return args.Count == 0 || args.All(a => a.StartsWith('-') || Regex.IsMatch(a, @"^[a-z]+\d+$"))
                ? (ReadOrWrite(), "ifconfig 只是查询")
                : (CommandEffect.Destructive, "ifconfig 带参数会改网卡设置");
        }
        if (ReadVerbs.Contains(exe))
        {
            return (ReadOrWrite(), $"{exe} 只是查询");
        }
        if (WriteVerbs.Contains(exe))
        {
            return (CommandEffect.Write, $"{exe} 会生成或写入文件");
        }
        return (CommandEffect.Unknown, "");
    }

    /// <summary>跳过前缀程序自己的参数（sudo -u x、xargs -n 1、timeout 10），停在真正要跑的程序上。</summary>
    private static int SkipOptions(IReadOnlyList<string> tokens, int i, string wrapper)
    {
        // 这些参数后面跟一个值
        var withValue = wrapper switch
        {
            "sudo" => new[] { "-u", "-g", "-C", "-D", "-h", "-p", "-r", "-t", "-U" },
            "xargs" => new[] { "-n", "-I", "-J", "-L", "-P", "-s", "-E", "-d", "-R", "-S" },
            "nice" => new[] { "-n" },
            "env" => new[] { "-u", "-P", "-S", "-C" },
            "stdbuf" => new[] { "-i", "-o", "-e" },
            "timeout" or "gtimeout" => new[] { "-s", "-k", "--signal", "--kill-after" },
            _ => Array.Empty<string>(),
        };
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t == "--")
            {
                return i + 1;
            }
            if (!t.StartsWith('-'))
            {
                break;
            }
            i += withValue.Contains(t) ? 2 : 1;
        }
        // timeout 10 cmd：第一个不带 - 的是时长
        if (wrapper is "timeout" or "gtimeout" && i < tokens.Count && Regex.IsMatch(tokens[i], @"^\d+(\.\d+)?[smhd]?$"))
        {
            i++;
        }
        return i;
    }

    /// <summary>/usr/bin/rm、"rm" → rm。</summary>
    public static string Name(string token)
    {
        var t = token.Trim('"', '\'', '(', ')', '{', '}');
        var slash = t.LastIndexOf('/');
        return slash >= 0 && slash < t.Length - 1 ? t[(slash + 1)..] : t;
    }
}
