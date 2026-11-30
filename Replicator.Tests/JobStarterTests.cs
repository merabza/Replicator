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

    //JobStarter-ის ლოგის პარამეტრები: გამოთვლილი შემდეგი გაშვების დრო და დრო, რომელსაც ტაიმერი ელოდება
    private const string PlannedTimeKey = "MinNexStartTime";
    private const string AwaitedTimeKey = "_nextJobDateTime";

    //ერთჯერადი განრიგის დრო ყოველთვის მომავალშია, ამიტომ დაგეგმილი დრო ზუსტად ეს უნდა იყოს
    private static readonly DateTime OnceStartTime = DateTime.Today.AddDays(2).Add(new TimeSpan(10, 30, 0));

    private readonly string _instructionsFileName;
    private readonly Mock<ILogger> _logger = new();
    private readonly ProcessManager _processManager;
    private readonly Mock<IProcesses> _processes = new();
    private readonly string _rootFolder;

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

    // ---------- Helpers ----------

    private JobStarter CreateSut()
    {
        return new JobStarter(AppName, _logger.Object, Mock.Of<IHttpClientFactory>(), _processes.Object,
            _instructionsFileName);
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
