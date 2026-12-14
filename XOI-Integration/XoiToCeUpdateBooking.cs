using System;
using System.IO;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

using XOI_Integration.XOiRepository;
using XOI_Integration.XOiRepository.XOiDataModels;
using XOI_Integration.DataverseRepository;
using XOI_Integration.DataverseRepository.Provider;
using XOI_Integration.DataverseRepository.Operations;

namespace XOI_Integration
{
    public class XoiToCeUpdateBooking
    {
        private static readonly ConcurrentDictionary<string, DateTime> Recent = new();

        // The isolated worker injects the logger through the constructor; it can no longer
        // be a function parameter. Same name as the old parameter so the body is unchanged.
        private readonly ILogger _log;

        public XoiToCeUpdateBooking(ILogger<XoiToCeUpdateBooking> log)
        {
            _log = log;
        }

        [Function("XoiToCeUpdateBooking")]
        public async Task<IActionResult> Run(
            [HttpTrigger(AuthorizationLevel.Function, "post", Route = null)] HttpRequest req)
        {
            DataverseApi.Initialize(
                Environment.GetEnvironmentVariable("DataverseConnectionString"));

            _log.LogWarning("XoiToCeUpdateBooking triggered. [build: notes-deeplinks-v3]");

            string raw = await new StreamReader(req.Body).ReadToEndAsync();
            _log.LogInformation($"Webhook triggered: {raw}");

            var webhook = JsonConvert.DeserializeObject<XOiWebhookRequest>(raw);

            if (webhook == null || string.IsNullOrEmpty(webhook.JobId))
                return new BadRequestObjectResult("Invalid payload");

            string jobId = webhook.JobId;
            string workflowJobId = webhook.WorkflowJobId;

            try
            {
                // =====================================================
                // 1️⃣ Deduplicate webhook events
                // =====================================================
                string dedupKey = $"{jobId}_{workflowJobId}";
                DateTime now = DateTime.UtcNow;

                if (Recent.TryGetValue(dedupKey, out DateTime last)
                    && (now - last).TotalSeconds < 45)
                {
                    _log.LogWarning($"Duplicate webhook ignored for {dedupKey}");
                    return new OkObjectResult("Duplicate webhook ignored");
                }

                Recent[dedupKey] = now;

                // =====================================================
                // 2️⃣ Load Job Info
                // =====================================================
                var xOi = new XOiOperation(_log);
                var jobInfo = await xOi.GetJobAsync(jobId);

                jobInfo.WorkflowJobId = workflowJobId;
                _log.LogInformation($"workflowJobId received = {workflowJobId}");

                // =====================================================
                // 3️⃣ Resolve booking
                // First check if this workflowJobId is already stored on a booking
                // (handles webhook retries — prevents same workflowJobId written to multiple bookings)
                // If not found, fall through to positional first-empty
                // =====================================================
                var allBookings =
                    await BookableResourceBookingOperation
                        .GetBookableResourceBookingIdsAsync(jobId);

                Guid bookingId = Guid.Empty;

                // Check if workflowJobId already assigned to a booking (idempotency)
                if (!string.IsNullOrEmpty(workflowJobId))
                {
                    bookingId = await BookableResourceBookingOperation
                        .GetBookingIdByWorkflowJobIdAsync(workflowJobId);

                    if (bookingId != Guid.Empty)
                        _log.LogInformation($"workflowJobId already mapped to booking {bookingId} — reusing");
                }

                // Not yet assigned — resolve by per-workflow assignee email + closest scheduled date to webhook FiredAt
                XOiWorkSummaryToBookableResourceData wfSummaryForStep5 = null;
                if (bookingId == Guid.Empty && allBookings.Any())
                {
                    // Call getJob(workflowJobId) — returns per-workflow assignee, not job-level
                    _log.LogInformation($"Calling getJob({workflowJobId}) to resolve per-workflow assignee");
                    var workflowJobInfo = await xOi.GetJobAsync(workflowJobId);
                    var allAssigneeIds = workflowJobInfo?.AssigneeIds ?? new System.Collections.Generic.List<string>();
                    string assigneeEmail = allAssigneeIds.FirstOrDefault();
                    DateTime firedAt = webhook.FiredAt != default ? webhook.FiredAt : DateTime.UtcNow;

                    _log.LogInformation($"getJob({workflowJobId}) returned assigneeIds: [{string.Join(", ", allAssigneeIds)}]");
                    _log.LogInformation($"Using assigneeEmail: '{assigneeEmail}', firedAt: {firedAt} for booking resolution");

                    bookingId = await BookableResourceBookingOperation
                        .ResolveBookingByTechnicianAndDateAsync(
                            _log,
                            allBookings,
                            assigneeEmail,
                            firedAt);
                }

                // =====================================================
                // 4️⃣ Always write workflowJobId to resolved booking
                // Overwrites previous value to support multiple workflows on same booking
                // =====================================================
                if (bookingId != Guid.Empty && !string.IsNullOrEmpty(workflowJobId))
                {
                    await BookableResourceBookingOperation
                        .UpdateWorkflowJobIdOnBookingAsync(
                            bookingId,
                            workflowJobId);

                    _log.LogInformation($"workflowJobId {workflowJobId} mapped to booking {bookingId}");
                }

                // =====================================================
                // 5️⃣ WORKFLOW UPDATE (Asset creation + notes)
                // =====================================================
                if (!string.IsNullOrEmpty(workflowJobId))
                {
                    _log.LogInformation(
                        "🔹 Workflow update detected — technician notes scenario");

                    var wfSummary = wfSummaryForStep5 ?? await xOi.GetJobSummaryWorkflowAsync(jobId, workflowJobId);

                    jobInfo.WorkSummary = wfSummary;
                    // ✅ Asset creation/update — ONLY here
                    var assetData =
                        await xOi.GetJobSummaryAsync(jobId, workflowJobId);

                    var assetHandler =
                        new CustomerAssetDataHandler(_log);

                    // An asset problem (e.g. a dataplate with no serial number) used to throw
                    // here and skip the booking note entirely. Assets and notes are separate
                    // outcomes, so a failure in one must not cost the other.
                    try
                    {
                        await assetHandler.HandleCustomerAssetDataAsync(
                            assetData,
                            jobInfo,
                            jobId);
                    }
                    catch (Exception assetEx)
                    {
                        _log.LogError(assetEx, $"Customer asset processing failed for job {jobId}, workflowJobId {workflowJobId} — continuing with the booking note.");
                    }

                    _log.LogInformation(
                        wfSummary == null
                            ? "No workflow summary returned (empty, excluded or unreadable) — no booking note."
                            : wfSummary.IsFilled()
                                ? $"Workflow summary found for '{wfSummary.WorkflowName}' — writing booking note."
                                : "Workflow summary is empty — no booking note.");


                    if (wfSummary != null && wfSummary.IsFilled())
                    {
                        _log.LogInformation(
                            "🟢 Technician entered notes — creating booking note");

                        await BookableResourceBookingOperation
                            .CreateBookableResourceBookingNoteAsync(
                                _log,
                                wfSummary,
                                jobId,
                                bookingId);
                    }

                    // ✅ Association attempt (may or may not succeed yet)
                    await TryAssociateAssetAsync(_log, jobInfo, jobId);

                    return new OkObjectResult("Workflow job update handled");
                }

                // =====================================================
                // 6️⃣ NORMAL JOB UPDATE (Association retry ONLY)
                // =====================================================
                _log.LogInformation("🔸 Normal job update (retry association)");

                if (jobInfo.WorkSummary == null ||
                    !jobInfo.WorkSummary.IsFilled())
                {
                    jobInfo.WorkSummary =
                        await xOi.GetJobSummaryWorkflowAsync(jobId, null);
                }

                // ❌ NO asset creation here
                await TryAssociateAssetAsync(_log, jobInfo, jobId);

                _log.LogInformation(
                    "Skipping asset creation and note creation (normal job update)");

                return new OkObjectResult("Job update handled");
            }
            catch (Exception ex)
            {
                _log.LogError(
                    $"❌ Exception in XoiToCeUpdateBooking: {ex}");
                throw;
            }
        }

        // =====================================================
        // retry helper
        // =====================================================
        private static async Task TryAssociateAssetAsync(
            ILogger log,
            XOiJobInfo jobInfo,
            string jobId)
        {
            if (jobInfo?.WorkSummary == null || jobInfo.WorkSummary.CustomerAssetId == Guid.Empty)
            {
                log.LogInformation("No asset available for association retry.");
                return;
            }

            var bookingIds =
                await BookableResourceBookingOperation
                    .GetBookableResourceBookingIdsAsync(jobId);

            await CustomerAssetOperation
                .AssociateAssetToWorkOrderIncidentAsync(
                    log,
                    jobInfo.WorkSummary.CustomerAssetId,
                    bookingIds);
        }
    }
}





/*using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Extensions.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XOI_Integration.XOiRepository.XOiDataModels;
using System.Net.Http;
using System.Text;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using GraphQL;
using XOI_Integration.XOiRepository.XOiTokenProvider;
using System.Linq;
using XOI_Integration.XOiRepository;
using XOI_Integration.DataFactory.BaseObject;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using XOI_Integration.DataverseRepository.Operations;
using XOI_Integration.DataverseRepository.Provider;
using XOI_Integration.DataverseRepository;
using XOI_Integration.Helper;
using XOI_Integration.DataModels;
using System.Collections.Concurrent;

    
*/
/*
namespace XOI_Integration
{   public static class XoiToCeUpdateBooking
    {
        [FunctionName("XoiToCeUpdateBooking")]
        public static async Task<IActionResult> Run(
            [HttpTrigger(AuthorizationLevel.Function, "get", "post", Route = null)] HttpRequest req,
            ILogger _log)
        {

            DataverseApi.Initialize(System.Environment.GetEnvironmentVariable("DataverseConnectionString", EnvironmentVariableTarget.Process));

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();

            _log.LogInformation($"Webhook is triggered and gets values: \n{requestBody}");

            XOiWebhookRequest response = JsonConvert.DeserializeObject<XOiWebhookRequest>(requestBody);

            if (response.Event == "job_update" && !String.IsNullOrEmpty(response.WorkflowJobId))
            {
                _log.LogInformation("Webhook start operations");

                XOiOperation xOiOperation = new XOiOperation(_log);
                 
                var xOiToCustomerAssetData = await xOiOperation.GetJobSummaryAsync(response.JobId, response.WorkflowJobId);
                var xOiJobInfo = await xOiOperation.GetJobAsync(response.JobId);

                var customerAssetDataHandler = new CustomerAssetDataHandler(_log);
                await customerAssetDataHandler.HandleCustomerAssetDataAsync(xOiToCustomerAssetData, xOiJobInfo, response.JobId);

                var xOiWorkSummaryToBookableResourceData = await xOiOperation.GetJobSummaryWorkflowAsync(response.JobId, response.WorkflowJobId);

                //var boolableResourceBookingWorkSummarDataHandler = new BookableResourceWorkSummaryDataHandler(_log);
                //await boolableResourceBookingWorkSummarDataHandler.HandleBookableResourceWorkSummaryToNotesData(xOiWorkSummaryToBookableResourceData, response.JobId);
                //gg
                await BookableResourceWorkSummaryDataHandler.CreateBookableResourceBookingNoteAsync(
    _log,
    xOiWorkSummaryToBookableResourceData,
    response.JobId
);

                _log.LogInformation("Webhook end operations");

                return new OkObjectResult("XoiToCeUpdateBooking function completed");
            }
            else
            {
                _log.LogInformation("Nothing to Create or Update");
                return new BadRequestObjectResult("Nothing to Create or Update");
            }
        }
    }
}*/









/*using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Extensions.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using XOI_Integration.XOiRepository.XOiDataModels;
using System.Net.Http;
using System.Text;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using GraphQL;
using XOI_Integration.XOiRepository.XOiTokenProvider;
using System.Linq;
using XOI_Integration.XOiRepository;
using XOI_Integration.DataFactory.BaseObject;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using XOI_Integration.DataverseRepository.Operations;
using XOI_Integration.DataverseRepository.Provider;
using XOI_Integration.DataverseRepository;
using XOI_Integration.Helper;
using XOI_Integration.DataModels;
using System.Collections.Concurrent;

    
*/
/*
namespace XOI_Integration
{   public static class XoiToCeUpdateBooking
    {
        [FunctionName("XoiToCeUpdateBooking")]
        public static async Task<IActionResult> Run(
            [HttpTrigger(AuthorizationLevel.Function, "get", "post", Route = null)] HttpRequest req,
            ILogger _log)
        {

            DataverseApi.Initialize(System.Environment.GetEnvironmentVariable("DataverseConnectionString", EnvironmentVariableTarget.Process));

            string requestBody = await new StreamReader(req.Body).ReadToEndAsync();

            _log.LogInformation($"Webhook is triggered and gets values: \n{requestBody}");

            XOiWebhookRequest response = JsonConvert.DeserializeObject<XOiWebhookRequest>(requestBody);

            if (response.Event == "job_update" && !String.IsNullOrEmpty(response.WorkflowJobId))
            {
                _log.LogInformation("Webhook start operations");

                XOiOperation xOiOperation = new XOiOperation(_log);
                 
                var xOiToCustomerAssetData = await xOiOperation.GetJobSummaryAsync(response.JobId, response.WorkflowJobId);
                var xOiJobInfo = await xOiOperation.GetJobAsync(response.JobId);

                var customerAssetDataHandler = new CustomerAssetDataHandler(_log);
                await customerAssetDataHandler.HandleCustomerAssetDataAsync(xOiToCustomerAssetData, xOiJobInfo, response.JobId);

                var xOiWorkSummaryToBookableResourceData = await xOiOperation.GetJobSummaryWorkflowAsync(response.JobId, response.WorkflowJobId);

                //var boolableResourceBookingWorkSummarDataHandler = new BookableResourceWorkSummaryDataHandler(_log);
                //await boolableResourceBookingWorkSummarDataHandler.HandleBookableResourceWorkSummaryToNotesData(xOiWorkSummaryToBookableResourceData, response.JobId);
                //gg
                await BookableResourceWorkSummaryDataHandler.CreateBookableResourceBookingNoteAsync(
    _log,
    xOiWorkSummaryToBookableResourceData,
    response.JobId
);

                _log.LogInformation("Webhook end operations");

                return new OkObjectResult("XoiToCeUpdateBooking function completed");
            }
            else
            {
                _log.LogInformation("Nothing to Create or Update");
                return new BadRequestObjectResult("Nothing to Create or Update");
            }
        }
    }
}*/