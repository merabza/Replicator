using System;
using System.Collections.Generic;
using Xunit;

namespace Replicator.Tests;

public sealed class InstructionsFileProtectionTests
{
    [Theory]
    [InlineData("/var/lib/Replicator/Prod/Replicator.json", "/", "/var", "/var/lib", "/var/lib/Replicator",
        "/var/lib/Replicator/Prod", "/var/lib/Replicator/Prod/Replicator.json")]
    //ზედმეტ "/"-ს Linux-იც უგულებელყოფს
    [InlineData("//etc//Replicator.json", "/", "/etc", "/etc/Replicator.json")]
    public void GetFileAndParents_ReturnsFileAndAllItsParentsFromRootDown(string filePath,
        params string[] expectedPaths)
    {
        // Act
        List<string>? paths = InstructionsFileProtection.GetFileAndParents(filePath);

        // Assert
        Assert.Equal(expectedPaths, paths);
    }

    //შედარებითი ბილიკი მიმდინარე ფოლდერზეა დამოკიდებული, ხოლო .. symlink-ის გავლით სხვა ფოლდერში გადაიყვანს:
    //შემოწმებული და გახსნილი ფაილი შეიძლება განსხვავდებოდეს
    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("Replicator.json")]
    [InlineData("sec/replicator.json")]
    [InlineData("/var/lib/Replicator/../Replicator/Prod/Replicator.json")]
    [InlineData("/var/lib/./Replicator/Prod/Replicator.json")]
    public void GetFileAndParents_NotAbsoluteOrWithDotParts_ReturnsNull(string filePath)
    {
        // Act
        List<string>? paths = InstructionsFileProtection.GetFileAndParents(filePath);

        // Assert
        Assert.Null(paths);
    }

    //%u და %f რიცხვებია და ენის პარამეტრებზე არ არის დამოკიდებული; -L არ არის, ამიტომ symlink-ს stat თვითონ აღწერს
    [Fact]
    public void GetStatArguments_DescribesEveryPathItselfWithNumbers()
    {
        // Act
        string arguments = InstructionsFileProtection.GetStatArguments(["/", "/var/lib/Replicator.json"]);

        // Assert
        Assert.Equal("-c \"%u %f\" \"/\" \"/var/lib/Replicator.json\"", arguments);
    }

    [Theory]
    //drwxr-xr-x root
    [InlineData("0 41ed", false)]
    //drwx------ root
    [InlineData("0 41c0", false)]
    //-rw------- root
    [InlineData("0 8180", true)]
    //-rw-r--r-- root: სხვებს ფაილის წაკითხვა შეუძლიათ, შეცვლა არა
    [InlineData("0 81a4", true)]
    public void GetUnprotectedReason_RootPathWithoutWriteAccessOfGroupAndOthers_ReturnsNull(string statLine,
        bool isFile)
    {
        // Act
        string? reason = InstructionsFileProtection.GetUnprotectedReason(statLine, isFile);

        // Assert
        Assert.Null(reason);
    }

    [Theory]
    //drwxr-x--- merab, მაგალითად /home/merab
    [InlineData("1000 41e8", false, "is owned by uid 1000, not by root")]
    //-rw-r--r-- merab
    [InlineData("1000 81a4", true, "is owned by uid 1000, not by root")]
    //drwxrwxr-x root
    [InlineData("0 41fd", false, "is writable by group or others")]
    //drwxrwxrwt root, მაგალითად /tmp
    [InlineData("0 43ff", false, "is writable by group or others")]
    //-rw-rw-r-- root
    [InlineData("0 81b4", true, "is writable by group or others")]
    //-rw-r--rw- root
    [InlineData("0 81a6", true, "is writable by group or others")]
    //lrwxrwxrwx root
    [InlineData("0 a1ff", false, "is a symbolic link")]
    [InlineData("0 a1ff", true, "is a symbolic link")]
    //-rw-r--r-- root ფოლდერის ადგილას
    [InlineData("0 81a4", false, "is not a folder")]
    //drwx------ root ფაილის ადგილას
    [InlineData("0 41c0", true, "is not a regular file")]
    public void GetUnprotectedReason_UnprotectedPath_ReturnsReason(string statLine, bool isFile,
        string expectedReason)
    {
        // Act
        string? reason = InstructionsFileProtection.GetUnprotectedReason(statLine, isFile);

        // Assert
        Assert.Equal(expectedReason, reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0 81a4 file")]
    [InlineData("root 81a4")]
    [InlineData("-1 81a4")]
    [InlineData("0 -rw-r--r--")]
    public void GetUnprotectedReason_UnexpectedLine_ReturnsReason(string statLine)
    {
        // Act
        string? reason = InstructionsFileProtection.GetUnprotectedReason(statLine, true);

        // Assert
        Assert.Equal($"has unexpected stat output '{statLine}'", reason);
    }

    [Fact]
    public void FindUnprotectedPath_FileAndFoldersProtected_ReturnsNull()
    {
        // Act
        string? unprotectedPath = InstructionsFileProtection.FindUnprotectedPath(
            [
                "/", "/var", "/var/lib", "/var/lib/Replicator", "/var/lib/Replicator/Prod",
                "/var/lib/Replicator/Prod/Replicator.json"
            ], "0 41ed\r\n0 41ed\r\n0 41ed\r\n0 41c0\r\n0 41c0\r\n0 8180\r\n");

        // Assert
        Assert.Null(unprotectedPath);
    }

    //riga-ს დღევანდელი ბილიკი: ფაილი merab-ის საშინაო ფოლდერშია, ამიტომ merab-ს შეუძლია sec-ის სახელის შეცვლა და მის
    //ადგილას თავისი ფოლდერის ჩადება, თუნდაც ფაილი და sec root-ს ეკუთვნოდეს
    [Fact]
    public void FindUnprotectedPath_FileInFilesUserHome_ReturnsFilesUserHome()
    {
        // Act
        string? unprotectedPath = InstructionsFileProtection.FindUnprotectedPath(
            ["/", "/home", "/home/merab", "/home/merab/sec", "/home/merab/sec/replicator.json"],
            "0 41ed\n0 41ed\n1000 41e8\n0 41c0\n0 8180\n");

        // Assert
        Assert.Equal("/home/merab is owned by uid 1000, not by root", unprotectedPath);
    }

    [Fact]
    public void FindUnprotectedPath_FileWritableByOthers_ReturnsFile()
    {
        // Act
        string? unprotectedPath =
            InstructionsFileProtection.FindUnprotectedPath(["/", "/etc", "/etc/Replicator.json"],
                "0 41ed\n0 41ed\n0 81b6\n");

        // Assert
        Assert.Equal("/etc/Replicator.json is writable by group or others", unprotectedPath);
    }

    [Fact]
    public void FindUnprotectedPath_StatReturnedFewerLines_ReturnsReason()
    {
        // Act
        string? unprotectedPath =
            InstructionsFileProtection.FindUnprotectedPath(["/", "/var/lib/Replicator.json"], "0 41ed\n");

        // Assert
        Assert.Equal("stat returned 1 line(s) for 2 paths", unprotectedPath);
    }

    //Windows-ზე (მაგ. PAZISI) და Linux-ზე root-ის გარეშე ფაილი არ მოწმდება და stat არ ეშვება
    [Fact]
    public void FindProblem_WhenNotRunningAsRootOnLinux_ReturnsNull()
    {
        //Linux-ზე root-ით გაშვებისას ეს ტესტი არაფერს ამოწმებს
        if (OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess)
        {
            return;
        }

        // Act
        string? problem = InstructionsFileProtection.FindProblem("sec/replicator.json");

        // Assert
        Assert.Null(problem);
    }
}
