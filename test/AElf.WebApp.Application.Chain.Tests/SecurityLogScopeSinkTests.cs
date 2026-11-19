using System;
using System.Collections.Generic;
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

public class SecurityLogScopeSinkTests
{
    [Theory]
    [InlineData("ColoredConsoleAppender")]
    [InlineData("RollingLogFileAppender")]
    public async Task Default_Layouts_Persist_Request_And_Parent_Scopes(string appenderName)
    {
        var original = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "log4net.config"));
        var layout = original.Root.Elements("appender").Single(a => (string)a.Attribute("name") == appenderName)
            .Element("layout");
        var captureName = "SecurityScope-" + Guid.NewGuid().ToString("N");
        var config = new XDocument(new XElement("log4net",
            new XElement("appender", new XAttribute("name", captureName),
                new XAttribute("type", "log4net.Appender.MemoryAppender"),
                new XElement("fix", new XAttribute("value", "All")), new XElement(layout)),
            new XElement("root", new XElement("level", new XAttribute("value", "ALL")),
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
            var scopeLogger = factory.CreateLogger<SecurityLogScopeSinkTests>();
            var code = File.ReadAllBytes(typeof(SecurityLogScopeSinkTests).Assembly.Location);
            var transactionId = HashHelper.ComputeFrom("same-transaction").ToHex();
            var parentId = HashHelper.ComputeFrom("parent-transaction").ToHex();
            for (var i = 0; i < 2; i++)
            {
                using (scopeLogger.BeginScope(new Dictionary<string, object>
                {
                    ["RequestId"] = "request-" + i,
                    ["Endpoint"] = "executeTransaction",
                    ["ChainId"] = 123,
                    ["TransactionId"] = transactionId,
                    ["ParentTransactionId"] = parentId,
                    ["Depth"] = 1,
                    ["ExecutionSource"] = "inline",
                    ["ExecutionBlockHash"] = Hash.Empty.ToHex()
                }))
                {
                    (await service.CheckContractVersionAsync("0.0.0.0", new SmartContractRegistration
                    {
                        Category = KernelConstants.DefaultRunnerCategory,
                        Code = ByteString.CopyFrom(code), CodeHash = HashHelper.ComputeFrom(code)
                    })).IsSubsequentVersion.ShouldBeTrue();
                }
            }
            var capture = LogManager.GetAllRepositories().SelectMany(r => r.GetAppenders())
                .OfType<MemoryAppender>().Single(a => a.Name == captureName);
            var events = capture.GetEvents().Where(e => e.RenderedMessage.Contains("Stage=assembly_version")).ToList();
            events.Count.ShouldBe(2);
            for (var i = 0; i < events.Count; i++)
            {
                using var writer = new StringWriter(CultureInfo.InvariantCulture);
                capture.Layout.Format(writer, events[i]);
                var rendered = writer.ToString();
                rendered.ShouldContain("RequestId=request-" + i);
                rendered.ShouldContain("Endpoint=executeTransaction");
                rendered.ShouldContain("ChainId=123");
                rendered.ShouldContain("TransactionId=" + transactionId);
                rendered.ShouldContain("ParentTransactionId=" + parentId);
                rendered.ShouldContain("ExecutionSource=inline");
                rendered.ShouldContain("ExecutionBlockHash=" + Hash.Empty.ToHex());
                rendered.ShouldContain("ContractVersionRead");
                rendered.ShouldContain("CodeHash=" + HashHelper.ComputeFrom(code).ToHex());
            }
            runner.Verify(r => r.RunAsync(It.IsAny<SmartContractRegistration>()), Times.Never);
        }
        finally
        {
            File.Delete(configFile);
        }
    }
}
