using AgenticAI.Core.Interfaces;
using AgenticAI.Core.ZeroCode;
using AgenticAI.Core.ZeroCode.Models;
using AgenticAI.UIAutomation.Drivers;
using AgenticAI.WebUI.Hubs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using System.Text.Json;

namespace AgenticAI.WebUI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class DataDrivenController : ControllerBase
    {
        private readonly IHubContext<TestExecutionHub> _hubContext;

        public DataDrivenController(IHubContext<TestExecutionHub> hubContext)
        {
            _hubContext = hubContext;
        }

        /// <summary>
        /// Upload a CSV file and return parsed JSON rows for preview
        /// </summary>
        [HttpPost("upload-csv")]
        public async Task<IActionResult> UploadCsv(IFormFile file)
        {
            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, error = "No file uploaded" });
            }

            try
            {
                var rows = new List<Dictionary<string, string>>();

                using var reader = new StreamReader(file.OpenReadStream());
                var headerLine = await reader.ReadLineAsync();
                if (string.IsNullOrWhiteSpace(headerLine))
                {
                    return BadRequest(new { success = false, error = "CSV file is empty or has no header row" });
                }

                var headers = headerLine.Split(',').Select(h => h.Trim()).ToArray();

                while (!reader.EndOfStream)
                {
                    var line = await reader.ReadLineAsync();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    var values = line.Split(',').Select(v => v.Trim()).ToArray();
                    var row = new Dictionary<string, string>();

                    for (int i = 0; i < headers.Length && i < values.Length; i++)
                    {
                        row[headers[i]] = values[i];
                    }

                    rows.Add(row);
                }

                return Ok(new
                {
                    success = true,
                    headers,
                    rowCount = rows.Count,
                    data = rows
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = $"Failed to parse CSV: {ex.Message}" });
            }
        }

        /// <summary>
        /// Execute a scenario with data-driven test data
        /// </summary>
        [HttpPost("execute")]
        public async Task<IActionResult> ExecuteDataDriven([FromBody] DataDrivenRequest request)
        {
            if (string.IsNullOrEmpty(request.Module) || string.IsNullOrEmpty(request.ScenarioName))
            {
                return BadRequest(new { success = false, error = "Module and ScenarioName are required" });
            }

            if (request.DataRows == null || request.DataRows.Count == 0)
            {
                return BadRequest(new { success = false, error = "At least one data row is required" });
            }

            try
            {
                var manager = new ScenarioManager();
                var originalScenario = manager.LoadScenario(request.ScenarioName, request.Module);

                if (originalScenario == null)
                {
                    return NotFound(new { success = false, error = $"Scenario not found: {request.ScenarioName}" });
                }

                await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                    request.ScenarioName, "running",
                    $"Starting data-driven execution with {request.DataRows.Count} data row(s)...");

                var allResults = new List<object>();
                int passed = 0, failed = 0;

                for (int i = 0; i < request.DataRows.Count; i++)
                {
                    var dataRow = request.DataRows[i];
                    var iterationLabel = $"Iteration {i + 1}/{request.DataRows.Count}";

                    await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                        request.ScenarioName, "running",
                        $"{iterationLabel}: {JsonSerializer.Serialize(dataRow)}");

                    // Clone scenario and substitute placeholders
                    var clonedScenario = CloneAndSubstitute(originalScenario, dataRow);
                    clonedScenario.Name = $"{originalScenario.Name} [{iterationLabel}]";

                    try
                    {
                        var runner = new ZeroCodeTestRunner(async () =>
                        {
                            var driver = await WebDriverFactory.CreateDriverAsync();
                            return (IWebDriver)driver;
                        });

                        var result = await runner.ExecuteScenarioAsync(clonedScenario);

                        var statusStr = result.Status.ToString();
                        if (statusStr == "Passed") passed++;
                        else failed++;

                        allResults.Add(new
                        {
                            iteration = i + 1,
                            data = dataRow,
                            testName = clonedScenario.Name,
                            status = statusStr,
                            duration = result.Duration.ToString(),
                            error = result.ErrorMessage,
                            steps = result.Steps?.Select(s => new
                            {
                                name = s.StepName,
                                status = s.Status.ToString(),
                                error = s.ErrorMessage
                            })
                        });

                        await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                            request.ScenarioName, statusStr.ToLower(),
                            $"{iterationLabel}: {statusStr}");
                    }
                    catch (Exception iterEx)
                    {
                        failed++;
                        allResults.Add(new
                        {
                            iteration = i + 1,
                            data = dataRow,
                            testName = clonedScenario.Name,
                            status = "Failed",
                            duration = "0s",
                            error = iterEx.Message,
                            steps = Array.Empty<object>()
                        });

                        await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                            request.ScenarioName, "failed",
                            $"{iterationLabel}: Failed - {iterEx.Message}");
                    }
                }

                await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                    request.ScenarioName, "completed",
                    $"Data-driven execution complete. Passed: {passed}, Failed: {failed}");

                return Ok(new
                {
                    success = true,
                    summary = new
                    {
                        totalIterations = request.DataRows.Count,
                        passed,
                        failed,
                        scenario = request.ScenarioName,
                        module = request.Module
                    },
                    results = allResults
                });
            }
            catch (Exception ex)
            {
                await _hubContext.Clients.All.SendAsync("ReceiveTestUpdate",
                    request.ScenarioName, "failed", ex.Message);
                return BadRequest(new { success = false, error = ex.Message });
            }
        }

        /// <summary>
        /// Get a sample CSV template for a scenario (placeholder columns from action values)
        /// </summary>
        [HttpGet("template/{module}/{name}")]
        public IActionResult GetCsvTemplate(string module, string name)
        {
            try
            {
                var manager = new ScenarioManager();
                var scenario = manager.LoadScenario(name, module);

                if (scenario == null)
                {
                    return NotFound(new { success = false, error = "Scenario not found" });
                }

                // Extract all {{placeholder}} tokens from action values and locators
                var placeholders = new HashSet<string>();
                foreach (var action in scenario.Actions)
                {
                    ExtractPlaceholders(action.Value, placeholders);
                    ExtractPlaceholders(action.Locator, placeholders);
                }
                foreach (var assertion in scenario.Assertions)
                {
                    ExtractPlaceholders(assertion.ExpectedValue, placeholders);
                    ExtractPlaceholders(assertion.Locator, placeholders);
                }

                return Ok(new
                {
                    success = true,
                    scenario = name,
                    module,
                    placeholders = placeholders.ToList(),
                    csvHeader = string.Join(",", placeholders),
                    sampleRow = string.Join(",", placeholders.Select(p => $"sample_{p}"))
                });
            }
            catch (Exception ex)
            {
                return BadRequest(new { success = false, error = ex.Message });
            }
        }

        /// <summary>
        /// Clone a scenario and replace {{placeholder}} tokens with data values
        /// </summary>
        private TestScenario CloneAndSubstitute(TestScenario original, Dictionary<string, string> data)
        {
            var json = JsonSerializer.Serialize(original);
            var cloned = JsonSerializer.Deserialize<TestScenario>(json)!;

            // Replace placeholders in actions
            foreach (var action in cloned.Actions)
            {
                action.Value = SubstitutePlaceholders(action.Value, data);
                action.Locator = SubstitutePlaceholders(action.Locator, data);
            }

            // Replace placeholders in assertions
            foreach (var assertion in cloned.Assertions)
            {
                assertion.ExpectedValue = SubstitutePlaceholders(assertion.ExpectedValue, data);
                assertion.Locator = SubstitutePlaceholders(assertion.Locator, data);
            }

            // Replace in start URL too
            cloned.StartUrl = SubstitutePlaceholders(cloned.StartUrl, data) ?? cloned.StartUrl;

            return cloned;
        }

        private string? SubstitutePlaceholders(string? text, Dictionary<string, string> data)
        {
            if (string.IsNullOrEmpty(text)) return text;

            foreach (var kvp in data)
            {
                text = text.Replace($"{{{{{kvp.Key}}}}}", kvp.Value);
            }

            return text;
        }

        private void ExtractPlaceholders(string? text, HashSet<string> placeholders)
        {
            if (string.IsNullOrEmpty(text)) return;

            var regex = new System.Text.RegularExpressions.Regex(@"\{\{(\w+)\}\}");
            var matches = regex.Matches(text);
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                placeholders.Add(match.Groups[1].Value);
            }
        }
    }

    /// <summary>
    /// Request model for data-driven execution
    /// </summary>
    public class DataDrivenRequest
    {
        public string Module { get; set; } = "";
        public string ScenarioName { get; set; } = "";
        public List<Dictionary<string, string>> DataRows { get; set; } = new();
    }
}
