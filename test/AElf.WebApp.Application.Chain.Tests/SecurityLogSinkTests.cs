using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using AElf.Kernel;
using AElf.Kernel.SmartContract.Application;
using AElf.Kernel.SmartContract.Infrastructure;
using AElf.Types;
using Google.Protobuf;
using log4net;
using log4net.Appender;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace AElf.WebApp.Application.Chain.Tests;

public class SecurityLogSinkTests
{
    [Theory]
    [InlineData("ColoredConsoleAppender")]
    [InlineData("RollingLogFileAppender")]
    public async Task Default_Layouts_Persist_Handling_And_Full_Exception_Diagnostics_Without_Scopes(string appenderName)
    {
        var original = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "log4net.config"));
        var layout = original.Root.Elements("appender").Single(a => (string)a.Attribute("name") == appenderName)
            .Element("layout");
        var captureName = "SecurityLog-" + Guid.NewGuid().ToString("N");
        var config = new XDocument(new XElement("log4net",
            new XElement("appender", new XAttribute("name", captureName),
                new XAttribute("type", "log4net.Appender.MemoryAppender"),
                new XElement("fix", new XAttribute("value", "All")), new XElement(layout)),
            new XElement("root", new XElement("level", new XAttribute("value", "INFO")),
                new XElement("appender-ref", new XAttribute("ref", captureName)))));
        var configFile = Path.GetTempFileName();
        try
        {
            config.Save(configFile);
            using var factory = LoggerFactory.Create(builder => builder.AddProvider(new Log4NetProvider(
                new Log4NetProviderOptions
                {
                    LoggerRepository = captureName, Log4NetConfigFileName = configFile, Watch = false
                })));
            var runner = new Mock<ISmartContractRunner>();
            runner.SetupGet(r => r.Category).Returns(KernelConstants.DefaultRunnerCategory);
            runner.Setup(r => r.RunAsync(It.IsAny<SmartContractRegistration>()))
                .Throws(new InvalidOperationException("Submitted version code must not run."));
            var service = new SmartContractService(new SmartContractRunnerContainer(new[] { runner.Object }))
            {
                Logger = factory.CreateLogger<SmartContractService>()
            };
            var code = File.ReadAllBytes(typeof(SecurityLogSinkTests).Assembly.Location);
            (await service.CheckContractVersionAsync("0.0.0.0", new SmartContractRegistration
            {
                Category = KernelConstants.DefaultRunnerCategory,
                Code = ByteString.CopyFrom(code), CodeHash = HashHelper.ComputeFrom(code)
            })).IsSubsequentVersion.ShouldBeTrue();
            var failure = new InvalidOperationException("outer internal diagnostic", new IOException("inner diagnostic"));
            try { throw failure; }
            catch (Exception exception) { factory.CreateLogger<SecurityLogSinkTests>().LogError(exception, "Internal operation failed"); }
            var capture = LogManager.GetAllRepositories().SelectMany(r => r.GetAppenders())
                .OfType<MemoryAppender>().Single(a => a.Name == captureName);
            var events = capture.GetEvents().Where(e => e.RenderedMessage.Contains("ContractVersionRead")).ToList();
            events.Count.ShouldBe(1);
            using var writer = new StringWriter(CultureInfo.InvariantCulture);
            capture.Layout.Format(writer, events.Single());
            var rendered = writer.ToString();
            rendered.ShouldContain("ContractVersionRead");
            rendered.ShouldContain("CodeHash=" + HashHelper.ComputeFrom(code).ToHex());
            rendered.ShouldNotContain("RequestId=");
            rendered.ShouldNotContain("ExecutionBlockHash=");
            var error = capture.GetEvents().Single(e => e.RenderedMessage == "Internal operation failed");
            using var errorWriter = new StringWriter(CultureInfo.InvariantCulture);
            capture.Layout.Format(errorWriter, error);
            if (capture.Layout.IgnoresException) errorWriter.Write(error.GetExceptionString());
            errorWriter.ToString().ShouldContain("outer internal diagnostic");
            errorWriter.ToString().ShouldContain("inner diagnostic");
            errorWriter.ToString().ShouldContain(nameof(Default_Layouts_Persist_Handling_And_Full_Exception_Diagnostics_Without_Scopes));
            runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
        }
        finally
        {
            File.Delete(configFile);
        }
    }
}
