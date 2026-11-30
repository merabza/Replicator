using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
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
    private const string SoonScheduleName = "Soon";
    private const string LaterScheduleName = "Later";
    private const string DailyScheduleName = "Daily";
    private const string StepName = "Step";
    private const string NotProtectedProblem = "/home/merab is owned by uid 1000, not by root";

    //JobStarter-ის ლოგის პარამეტრები: გამოთვლილი შემდეგი გაშვების დრო, დრო, რომელსაც ტაიმერი ელოდება, მიზეზი, რის
    //გამოც ინსტრუქციების ფაილი არ ჩაიტვირთა, და მიზეზი, რის გამოც განრიგი არ დაიგეგმა
    private const string PlannedTimeKey = "MinNexStartTime";
    private const string AwaitedTimeKey = "_nextJobDateTime";
    private const string InstructionsFileProblemKey = "InstructionsFileProblem";
    private const string InvalidScheduleReasonKey = "InvalidScheduleReason";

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

    //დაგეგმილ განრიგს მის დრომდე სახელი გადაარქვეს: დრო რომ დგება, გასაშვები არაფერია, ახალი სახელით კი განრიგი
    //გადატვირთვის გარეშე იგეგმება
    [Fact]
    public async Task DoTimerEventAnswer_WhenPlannedScheduleWasRenamed_PlansItUnderNewName()
    {
        // Arrange
        DateTime soonStartTime = SoonStartTime();
        WriteInstructions(new Dictionary<string, JobSchedule> { [SoonScheduleName] = OnceSchedule(soonStartTime) });
        JobStarter sut = CreateSut();
        sut.Run();
        WriteInstructions(new Dictionary<string, JobSchedule> { [LaterScheduleName] = OnceSchedule(OnceStartTime) });
        await WaitUntilPassed(soonStartTime);

        // Act
        sut.DoTimerEventAnswer();

        // Assert
        Assert.Equal([soonStartTime, OnceStartTime], GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey));
    }

    //ერთადერთი დაგეგმილი განრიგი მის დრომდე გამორთეს: დასაგეგმი აღარაფერია, მაგრამ ფაილი ყოველ წუთს თავიდან იკითხება.
    //ხელახლა ჩართული განრიგის გამოტოვებული გაშვება აღარ ეშვება, ახალი განრიგი კი გადატვირთვის გარეშე იგეგმება
    [Fact]
    public async Task DoTimerEventAnswer_WhenOnlyPlannedScheduleWasDisabled_KeepsPlanningWithoutLateRun()
    {
        // Arrange
        DateTime soonStartTime = SoonStartTime();
        JobSchedule soonSchedule = OnceSchedule(soonStartTime);
        WriteInstructions(new Dictionary<string, JobSchedule> { [SoonScheduleName] = soonSchedule });
        JobStarter sut = CreateSut();
        sut.Run();
        soonSchedule.Enabled = false;
        WriteInstructions(new Dictionary<string, JobSchedule> { [SoonScheduleName] = soonSchedule });
        await WaitUntilPassed(soonStartTime);
        sut.DoTimerEventAnswer();
        soonSchedule.Enabled = true;
        WriteInstructions(new Dictionary<string, JobSchedule>
        {
            [SoonScheduleName] = soonSchedule, [LaterScheduleName] = OnceSchedule(OnceStartTime)
        });

        // Act
        sut.DoTimerEventAnswer();

        // Assert
        _processes.Verify(p => p.GetNewProcessManager(), Times.Never);
        Assert.Equal([soonStartTime, DateTime.MaxValue, OnceStartTime],
            GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey));
    }

    //Daily განრიგი FreqInterval-ის გარეშე (0) ადრე ნულზე გაყოფით სერვისს აჩერებდა
    [Fact]
    public void Run_WithDailyScheduleWithoutInterval_LogsErrorAndPlansOtherSchedules()
    {
        // Arrange
        WriteInstructions(new Dictionary<string, JobSchedule>
        {
            [DailyScheduleName] = new()
            {
                Enabled = true,
                ScheduleType = EScheduleType.Daily,
                DurationStartDate = DateTime.Today,
                DurationEndDate = DateTime.Today.AddYears(1)
            },
            [OnceScheduleName] = OnceSchedule(OnceStartTime)
        });
        JobStarter sut = CreateSut();

        // Act
        sut.Run();

        // Assert
        Assert.Equal(OnceStartTime, Assert.Single(GetLoggedValues<DateTime>(LogLevel.Information, PlannedTimeKey)));
        Assert.Equal("FreqInterval is 0, it must be at least 1",
            Assert.Single(GetLoggedValues<string>(LogLevel.Error, InvalidScheduleReasonKey)));
    }

    [Theory]
    [InlineData(EScheduleType.Daily, 1, EDailyFrequency.OccursOnce, 0)]
    [InlineData(EScheduleType.Daily, 7, EDailyFrequency.OccursManyTimes, 30)]
    //Once და AtStart განრიგები ინტერვალებს არ იყენებენ
    [InlineData(EScheduleType.Once, 0, EDailyFrequency.OccursManyTimes, 0)]
    [InlineData(EScheduleType.AtStart, 0, EDailyFrequency.OccursManyTimes, 0)]
    public void GetInvalidScheduleReason_ValidSchedule_ReturnsNull(EScheduleType scheduleType, int freqInterval,
        EDailyFrequency dailyFrequencyType, int freqSubDayInterval)
    {
        // Act
        string? reason = JobStarter.GetInvalidScheduleReason(new JobSchedule
        {
            ScheduleType = scheduleType,
            FreqInterval = freqInterval,
            DailyFrequencyType = dailyFrequencyType,
            FreqSubDayInterval = freqSubDayInterval
        });

        // Assert
        Assert.Null(reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void GetInvalidScheduleReason_DailyScheduleWithoutPositiveFreqInterval_ReturnsReason(int freqInterval)
    {
        // Act
        string? reason = JobStarter.GetInvalidScheduleReason(new JobSchedule
        {
            ScheduleType = EScheduleType.Daily, FreqInterval = freqInterval, FreqSubDayInterval = 30
        });

        // Assert
        Assert.Equal($"FreqInterval is {freqInterval}, it must be at least 1", reason);
    }

    //დღეში რამდენჯერმე გაშვებისას FreqSubDayInterval ნულზე გაყოფას იწვევდა
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void GetInvalidScheduleReason_ManyTimesADayWithoutPositiveSubDayInterval_ReturnsReason(
        int freqSubDayInterval)
    {
        // Act
        string? reason = JobStarter.GetInvalidScheduleReason(new JobSchedule
        {
            ScheduleType = EScheduleType.Daily,
            FreqInterval = 1,
            DailyFrequencyType = EDailyFrequency.OccursManyTimes,
            FreqSubDayInterval = freqSubDayInterval
        });

        // Assert
        Assert.Equal($"FreqSubDayInterval is {freqSubDayInterval}, it must be at least 1", reason);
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
        Dictionary<string, JobSchedule> jobSchedules = new() { [OnceScheduleName] = OnceSchedule(OnceStartTime) };
        if (withAtStartSchedule)
        {
            //AtStart განრიგს ნაბიჯები არ აქვს, ამიტომ მისი გაშვება მხოლოდ ProcessManager-ს ითხოვს
            jobSchedules.Add(AtStartScheduleName,
                new JobSchedule { Enabled = true, ScheduleType = EScheduleType.AtStart });
        }

        WriteInstructions(jobSchedules);
    }

    private void WriteInstructions(Dictionary<string, JobSchedule> jobSchedules)
    {
        var parameters = new ReplicatorParameters { JobSchedules = jobSchedules };
        //განრიგები მხოლოდ მაშინ იგეგმება, როცა ჩართული ნაბიჯი არსებობს. ნაბიჯი ორ დღეში გასაშვებ განრიგზეა მიბმული,
        //ამიტომ ტესტის დროს არ ეშვება
        parameters.RunProgramSteps.Add(StepName, new RunProgramStep { Enabled = true });
        parameters.JobsBySchedules.Add(new JobStepBySchedule(StepName, OnceScheduleName, 1));
        File.WriteAllText(_instructionsFileName, JsonConvert.SerializeObject(parameters));
    }

    private static JobSchedule OnceSchedule(DateTime startTime)
    {
        return new JobSchedule
        {
            Enabled = true,
            ScheduleType = EScheduleType.Once,
            DurationStartDate = startTime.Date,
            ActiveStartDayTime = startTime.TimeOfDay
        };
    }

    //2-3 წამში დადგება, წამის სიზუსტით, როგორც განრიგის დრო. ტესტი ამ დროს ელოდება, რომ დაგეგმილი დრო დადგეს
    private static DateTime SoonStartTime()
    {
        DateTime now = DateTime.Now;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)).AddSeconds(3);
    }

    private static async Task WaitUntilPassed(DateTime dateTime)
    {
        TimeSpan delay = dateTime - DateTime.Now + TimeSpan.FromMilliseconds(100);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay);
        }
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
