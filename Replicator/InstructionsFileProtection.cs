using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using SystemTools.SharedKernel;
using SystemTools.SystemToolsShared;

namespace Replicator;

//Linux: root-ით მომუშავე Replicator ინსტრუქციების ფაილს მხოლოდ მაშინ კითხულობს, როცა მისი შეცვლა მხოლოდ root-ს
//შეუძლია. ფაილი განსაზღვრავს, რას უშვებს root (RunProgramSteps და სხვა ნაბიჯები), ამიტომ ვისაც ფაილის ან მისი
//რომელიმე ფოლდერის შეცვლა შეუძლია, ის root-ის უფლებით ბრძანებებს გაუშვებს.
//ლოგიკა ინსტალერის LinuxServiceFilesProtection-ს (ToolsManagement) იმეორებს
internal static class InstructionsFileProtection
{
    //stat-ის %f-ის (raw mode, თექვსმეტობითში) ფაილის ტიპის ბიტები
    private const int FileTypeMask = 0xF000;
    private const int DirectoryType = 0x4000;
    private const int RegularFileType = 0x8000;
    private const int SymbolicLinkType = 0xA000;

    //null — ინსტრუქციების ფაილის ჩატვირთვა შეიძლება, სხვაგვარად მიზეზი, რის გამოც ის არ უნდა ჩაიტვირთოს.
    //შემოწმება მხოლოდ Linux-ზე root-ით მუშაობისას ხდება
    public static string? FindProblem(string filePath)
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess)
        {
            return null;
        }

        List<string>? paths = GetFileAndParents(filePath);
        if (paths is null)
        {
            return $"{filePath} is not an absolute path without . and .. parts";
        }

        //ლოგერი არ გადაეცემა, რომ ყოველმა შემოწმებამ stat-ის გამოტანა ლოგში არ ჩაწეროს. შეცდომის ტექსტი Result-ში ბრუნდება
        Result<(string, int)> statResult =
            StShared.RunProcessWithOutput(false, null, "stat", GetStatArguments(paths), null, false);
        return statResult.IsFailure
            ? statResult.Error.Description
            : FindUnprotectedPath(paths, statResult.Value.Item1);
    }

    //ფაილი და მისი ყველა მშობელი ფოლდერი "/"-მდე, ზემოდან ქვემოთ. მაგალითად /var/lib/Replicator/Prod/Replicator.json →
    //"/", /var, /var/lib, /var/lib/Replicator, /var/lib/Replicator/Prod, /var/lib/Replicator/Prod/Replicator.json.
    //null, თუ ბილიკი "/"-ით არ იწყება ან . ან .. ნაწილს შეიცავს: მაშინ შემოწმებული და გახსნილი ფაილი შეიძლება განსხვავდებოდეს
    public static List<string>? GetFileAndParents(string filePath)
    {
        string[] names = filePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!filePath.StartsWith('/') || names.Length == 0 || names.Any(name => name is "." or ".."))
        {
            return null;
        }

        List<string> paths = ["/"];
        string path = string.Empty;
        foreach (string name in names)
        {
            path = $"{path}/{name}";
            paths.Add(path);
        }

        return paths;
    }

    //stat-ის არგუმენტები: ყოველ ბილიკზე ერთი სტრიქონი "<მფლობელის uid> <raw mode>". რიცხვები ენის პარამეტრებზე (locale)
    //არ არის დამოკიდებული, ხოლო symlink-ს stat არ მიჰყვება და თვითონ მას აღწერს
    public static string GetStatArguments(IEnumerable<string> paths)
    {
        return $"-c \"%u %f\" {string.Join(' ', paths.Select(path => $"\"{path}\""))}";
    }

    //stat-ის გამოტანის შეფასება: პირველი ბილიკი, რომელიც დაცული არ არის, მიზეზთან ერთად; null — ყველა დაცულია.
    //ბოლო ბილიკი თვითონ ფაილია, დანარჩენი მისი ფოლდერებია
    public static string? FindUnprotectedPath(IReadOnlyList<string> paths, string statOutput)
    {
        string[] lines = statOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != paths.Count)
        {
            return $"stat returned {lines.Length} line(s) for {paths.Count} paths";
        }

        for (int i = 0; i < paths.Count; i++)
        {
            string? reason = GetUnprotectedReason(lines[i], i == paths.Count - 1);
            if (reason is not null)
            {
                return $"{paths[i]} {reason}";
            }
        }

        return null;
    }

    //stat-ის ერთი სტრიქონი "<uid> <raw mode>". null ნიშნავს, რომ ეს ნამდვილი ფოლდერია (isFile-ისას ჩვეულებრივი ფაილი,
    //არა symlink), root-ს ეკუთვნის და ჯგუფს და სხვებს მასში ჩაწერა არ შეუძლიათ
    public static string? GetUnprotectedReason(string statLine, bool isFile)
    {
        string[] parts = statLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[0].All(char.IsAsciiDigit) || !int.TryParse(parts[1],
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rawMode))
        {
            return $"has unexpected stat output '{statLine}'";
        }

        int fileType = rawMode & FileTypeMask;
        if (fileType == SymbolicLinkType)
        {
            return "is a symbolic link";
        }

        if (isFile && fileType != RegularFileType)
        {
            return "is not a regular file";
        }

        if (!isFile && fileType != DirectoryType)
        {
            return "is not a folder";
        }

        if (parts[0] != "0")
        {
            return $"is owned by uid {parts[0]}, not by root";
        }

        if (((UnixFileMode)rawMode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != UnixFileMode.None)
        {
            return "is writable by group or others";
        }

        return null;
    }
}
