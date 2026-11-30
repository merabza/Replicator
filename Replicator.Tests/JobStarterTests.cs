using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using ReplicatorShared.Data.Models;
using ReplicatorShared.Data.Steps;
using SystemTools.BackgroundTasks;
using SystemTools.SystemToolsShared;
using Xunit;

namespace Replicator.Tests;

public sealed class JobStarterTests : IDisposable
{
    private const string AppName = "Replicator";
    private const string AtStartScheduleName = "AtStart";
    private const string OnceScheduleName = "Once";
    private const string StepName = "Step";
    private const string NotProtectedProblem = "/home/merab is owned by uid 1000, not by root";

    //JobStarter-ის ლოგის პარამეტრები: გამოთვლილი შემდეგი გაშვების დრო, დრო, რომელსაც ტაიმერი ელოდება, და მიზეზი,
    //რის გამოც ინსტრუქციების ფაილი არ ჩაიტვირთა
    private const string PlannedTimeKey = "MinNexStartTime";
    private const string AwaitedTimeKey = "_nextJobDateTime";
    private const string InstructionsFileProblemKey = "InstructionsFileProblem";

    //ერთჯერადი განრიგის დრო ყოველთვის მომავალშია, ამიტომ დაგეგმილი დრო ზუსტად ეს უნდა იყოს
    private static readonly DateTime OnceStartTime = DateTime.Today.AddDays(2).Add(new TimeSpan(10, 30, 0));

    private readonly string _instructionsFileName;
    private readonly Mock<ILogger> _logger = new();
    private readonly ProcessManager _processManager;
    private readonly Mock<IProcesses> _processes = new();
    private readonly string _rootFolder;

    //ინსტრუქციების ფაილის დაცვის შემოწმების პასუხი: null — ფაილი დაცულია
    private string? _instructionsFileProblem;

    public JobStarterTests()
    {
        //ინსტრუქციების ფაილის წაკითხვის შეცდომის შემდეგ StShared კლავიშის დაჭერას არ დაელოდოს
        StShared.SkipPause = true;
        _rootFolder = Directory.CreateTempSubdirectory("JobStarterTests_").FullName;
        _instructionsFileName = Path.Combine(_rootFolder, "Replicator.json");
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        _processManager = new ProcessManager(_logger.Object);
        _processes.Setup(p => p.GetNewProcessManager()).Returns(_processManager);
    }

    public void Dispose()
    {
        _processManager.Dispose();
        Directory.Delete(_rootFolder, true);
    }

    [Fact]
    public void Run_WithAtStartSchedule_RunsItAndPlansTimeBasedSchedule()
    {
        // Arrange
        WriteInstructions(true);
        JobStarter sut = CreateSut();

        // Act
        sut.Run();

        // Assert
        _processes.Verify(p => p.GetNewProcessManager(), Times.Once);
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey)));
    }

    [Fact]
    public void Run_WithoutAtStartSchedule_PlansTimeBasedSchedule()
    {
        // Arrange
        WriteInstructions(false);
        JobStarter sut = CreateSut();

        // Act
        sut.Run();
        sut.DoTimerEventAnswer();

        // Assert
        _processes.Verify(p => p.GetNewProcessManager(), Times.Never);
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey)));
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, AwaitedTimeKey)));
    }

    [Fact]
    public void DoTimerEventAnswer_WhenInstructionsFileWasMissingAtStart_PlansAfterFileAppears()
    {
        // Arrange
        JobStarter sut = CreateSut();
        sut.Run();
        Assert.Empty(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey));
        WriteInstructions(true);

        // Act
        sut.DoTimerEventAnswer();
        sut.DoTimerEventAnswer();

        // Assert
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey)));
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, AwaitedTimeKey)));
    }

    //ფაილი არ იკითხება, AtStart არ ეშვება და არაფერი იგეგმება. შემოწმება ყოველ წუთს მეორდება
    [Fact]
    public void Run_WhenInstructionsFileIsNotProtected_LogsErrorAndRunsNoJobs()
    {
        // Arrange
        WriteInstructions(true);
        _instructionsFileProblem = NotProtectedProblem;
        JobStarter sut = CreateSut();

        // Act
        sut.Run();
        sut.DoTimerEventAnswer();

        // Assert
        _processes.Verify(p => p.GetNewProcessManager(), Times.Never);
        Assert.Empty(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey));
        Assert.Equal([NotProtectedProblem, NotProtectedProblem],
            GetLoggedValues<string>(LogLevel.Error, InstructionsFileProblemKey));
    }

    [Fact]
    public void DoTimerEventAnswer_WhenInstructionsFileBecomesProtected_PlansTimeBasedSchedule()
    {
        // Arrange
        WriteInstructions(true);
        _instructionsFileProblem = NotProtectedProblem;
        JobStarter sut = CreateSut();
        sut.Run();
        _instructionsFileProblem = null;

        // Act
        sut.DoTimerEventAnswer();

        // Assert
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey)));
    }

    // ---------- Helpers ----------

    private JobStarter CreateSut()
    {
        return new JobStarter(AppName, _logger.Object, Mock.Of<IHttpClientFactory>(), _processes.Object,
            _instructionsFileName, FindInstructionsFileProblem);
    }

    //ინსტრუქციების ფაილის დაცვის შემოწმების შემცვლელი. მოწმდება სწორედ ის ფაილი, რომელიც უნდა ჩაიტვირთოს
    private string? FindInstructionsFileProblem(string fileName)
    {
        Assert.Equal(_instructionsFileName, fileName);
        return _instructionsFileProblem;
    }

    private void WriteInstructions(bool withAtStartSchedule)
    {
        var parameters = new ReplicatorParameters();
        if (withAtStartSchedule)
        {
            //AtStart განრიგს ნაბიჯები არ აქვს, ამიტომ მისი გაშვება მხოლოდ ProcessManager-ს ითხოვს
            parameters.JobSchedules.Add(AtStartScheduleName,
                new JobSchedule { Enabled = true, ScheduleType = EScheduleType.AtStart });
        }

        parameters.JobSchedules.Add(OnceScheduleName,
            new JobSchedule
            {
                Enabled = true,
                ScheduleType = EScheduleType.Once,
                DurationStartDate = OnceStartTime.Date,
                ActiveStartDayTime = OnceStartTime.TimeOfDay
            });
        //ნაბიჯი საჭიროა, რომ განრიგი დაიგეგმოს. ის ორ დღეში უნდა გაეშვას, ამიტომ ტესტის დროს არ ეშვება
        parameters.RunProgramSteps.Add(StepName, new RunProgramStep { Enabled = true });
        parameters.JobsBySchedules.Add(new JobStepBySchedule(StepName, OnceScheduleName, 1));
        File.WriteAllText(_instructionsFileName, JsonConvert.SerializeObject(parameters));
    }

    //ლოგში logLevel დონით და key პარამეტრით ჩაწერილი მნიშვნელობები
    private List<T> GetLoggedValues<T>(LogLevel logLevel, string key)
    {
        return
        [
            .. _logger.Invocations
                .Where(i => i.Method.Name == nameof(ILogger.Log) && i.Arguments[0] is LogLevel level &&
                            level == logLevel)
                .Select(i => i.Arguments[2]).OfType<IEnumerable<KeyValuePair<string, object?>>>()
                .SelectMany(state => state).Where(kvp => kvp.Key == key).Select(kvp => kvp.Value).OfType<T>()
        ];
    }
}
