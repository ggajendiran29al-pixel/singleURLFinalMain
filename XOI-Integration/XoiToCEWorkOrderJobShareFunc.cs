using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using XOI_Integration.DataFactory;
using XOI_Integration.DataFactory.BaseObject;
using XOI_Integration.DataModels.Enums;
using XOI_Integration.DataFactory.InheritedObjects.OperationsForInheritedObjects;
using XOI_Integration.DataverseRepository;
using XOI_Integration.DataverseRepository.Operations;
using XOI_Integration.DataverseRepository.Provider;
using XOI_Integration.Helper;
using XOI_Integration.XOiRepository;
using XOI_Integration.XOiRepository.XOiDataModels;

namespace XOI_Integration
{
    public class XoiToCEWorkOrderJobShareFunc
    {
        // The isolated worker injects the logger through the constructor; it can no longer
        // be a function parameter. Named `log` so the body is unchanged.
        private readonly ILogger log;

        public XoiToCEWorkOrderJobShareFunc(ILogger<XoiToCEWorkOrderJobShareFunc> logger)
        {
            log = logger;
        }

        [Function("XoiToCEWorkOrderJobShare")]
        public async Task RunAsync(
            [ServiceBusTrigger("xoitoceworkorderjobshare", Connection = "SBConnection")]
            string message)
        {
            // Build marker: three rounds of diagnosis were spent unable to tell which
            // build was live. If this line is absent from the log, the deployment is old.
            log.LogWarning("XoiToCEWorkOrderJobShare triggered. [build: notes-deeplinks-v1]");
            DataverseApi.Initialize(Environment.GetEnvironmentVariable("DataverseConnectionString"));

            Guid bookingId = DeserializeJSON.GetBookableResourceBookingId(message);
            log.LogInformation($"Processing BRB: {bookingId}");

            JobRelatedData jobData = await JobRelatedDataFactory.CreateAsync(bookingId);
            await jobData.LoadData();

            bool isProject = jobData.ProjectId != Guid.Empty;
            bool isWorkOrder = jobData.WorkOrderId != Guid.Empty;

            log.LogInformation($"Booking type — WorkOrder: {isWorkOrder}, Project: {isProject}");

            //GG added on 9/24/2026
            // Backfill path for work orders that predate the XOi Job Owner field. Running
            // the sync here — ahead of the reuse and create branches, which both return
            // early — means touching an existing booking is enough to populate its work
            // order, which is how older records get filled in bulk.
            //
            // Gated, because a bulk booking update also drags the rest of this function
            // along: a getJob per booking and an updateJob wherever the resolved owner
            // differs from what XOi holds. Off by default so production is unchanged
            // until EnableWorkOrderOwnerBackfill is set, and switching it back off needs
            // no deployment.
            //
            // The first-booking path in XOiToBookableResourceDataHandler is deliberately
            // NOT gated — that is the permanent behaviour and must keep working when this
            // is off.
            if (isWorkOrder && IsWorkOrderOwnerBackfillEnabled())
            {
                try
                {
                    await BookableResourceBookingOperation
                        .SetWorkOrderOwnerFromFirstBookingAsync(log, jobData.WorkOrderId);
                }
                catch (Exception ex)
                {
                    // An owner-sync problem must never block the XOi job flow
                    log.LogError(ex, "Setting work order XOi job owner failed — continuing.");
                }
            }

            // 1️⃣ Check if parent entity already has an XOi job
            string existingJobId = null;

            if (isWorkOrder)
                existingJobId = await WorkOrderOperation.GetXOiJobIdAsync(jobData.WorkOrderId);
            else if (isProject)
                existingJobId = await ProjectOperation.GetXOiJobIdAsync(jobData.ProjectId);

            // Only needed when the parent has no job yet; the reuse path below ignores them.
            string bookingJobId = null;
            OperationType operationType = OperationType.Update;
            XOiJobClaimOperation.Claim claim = null;

            if (string.IsNullOrEmpty(existingJobId))
            {
                bookingJobId = await BookableResourceBookingOperation.GetXOiJobIdAsync(bookingId);
                operationType = XOiOperationType.DetermineOperationType(message, bookingJobId);

                // Two messages for one work order (Create then Update, or two bookings created
                // together) used to both reach createJob here and leave a duplicate job in
                // XOi. Claim the parent first: one message wins and creates; the others wait
                // for its job ID and take the reuse path instead.
                if (operationType == OperationType.Create && (isWorkOrder || isProject))
                {
                    claim = await XOiJobClaimOperation.AcquireAsync(
                        log,
                        isWorkOrder ? "msdyn_workorder" : "sis_project",
                        isWorkOrder ? jobData.WorkOrderId : jobData.ProjectId);

                    existingJobId = claim.ExistingJobId;
                }
            }

            if (!string.IsNullOrEmpty(existingJobId))
            {
                log.LogInformation($"Reusing existing job: {existingJobId}");

                Guid firstBookingId = await BookableResourceBookingOperation.GetBookableResourceBookingIdAsync(existingJobId);

                var xoiOp = new XOiOperation(log);

                // getJob is needed at most once per run: by the link copy when no booking
                // holds the deep links, and by the assignee check below.
                var jobCache = new XOiJobCache(xoiOp, existingJobId);

                // Runs even when no booking carries the job ID yet, so the current booking
                // still gets the job and its links (rebuilt from XOi if necessary).
                await BookableResourceBookingOperation.CopyJobDetailsToCurrentAsync(
                    log,
                    bookingId,
                    existingJobId,
                    jobCache.GetAsync
                );

                if (firstBookingId != Guid.Empty)
                {
                    log.LogInformation($"Found first booking: {firstBookingId}");

                    // XOi supports a single assignee per job — "Currently only one Assignee
                    // ID is supported" — and that assignee is the job owner, the only one
                    // who can close the job. So push the nominated owner alone rather than
                    // every technician on the work order; the others keep access through
                    // the Vision deep link and can still complete workflows.
                    // The edited booking's own nomination wins: the plugin fires for the
                    // booking the dispatcher just touched, so that value is the freshest
                    // intent and needs no timestamp comparison. Falling back to a
                    // nomination held on another booking keeps it alive through unrelated
                    // edits — a resource swap does not revoke an explicit nomination.
                    string bookingNomination =
                        BookableResourceBookingOperation.GetXOiJobOwnerEmail(bookingId, log);

                    string jobNomination = bookingNomination == null
                        ? await BookableResourceBookingOperation.GetXOiJobOwnerEmailForJobAsync(log, existingJobId)
                        : null;

                    string ownerEmail =
                        bookingNomination
                        ?? jobNomination
                        ?? await BookableResourceBookingOperation.GetTechnicianEmailFromBookingAsync(firstBookingId);

                    string ownerSource =
                        bookingNomination != null ? $"nomination on edited booking {bookingId}"
                        : jobNomination != null ? "nomination on another booking of this job"
                        : $"fallback to first booking {firstBookingId} technician";

                    log.LogInformation($"XOi job owner resolved to {ownerEmail ?? "nothing"} via {ownerSource}.");

                    if (string.IsNullOrEmpty(ownerEmail))
                    {
                        log.LogWarning($"No XOi job owner could be resolved for job {existingJobId} — skipping updateJob");
                        return;
                    }

                    var allEmails = new HashSet<string>(new[] { ownerEmail }, StringComparer.OrdinalIgnoreCase);
                    jobData.AssigneeIds = allEmails.ToList();

                    // Skip the XOi mutation when the assignee already matches what XOi holds.
                    // The Booking Update plugin fires on all attributes and re-fires on the
                    // writes made just above, so without this every re-trigger sent another
                    // updateJob. Splitting on commas normalises any legacy value left by the
                    // earlier joined-string payload so those compare correctly too.
                    var currentJob = await jobCache.GetAsync();
                    var xoiEmails = new HashSet<string>(
                        (currentJob?.AssigneeIds ?? new List<string>())
                            .SelectMany(id => (id ?? string.Empty).Split(','))
                            .Select(id => id.Trim())
                            .Where(id => !string.IsNullOrEmpty(id)),
                        StringComparer.OrdinalIgnoreCase);

                    if (xoiEmails.Count > 0 && xoiEmails.SetEquals(allEmails))
                    {
                        log.LogInformation($"XOi job {existingJobId} already owned by {ownerEmail} — skipping updateJob");
                        return;
                    }

                    log.LogInformation($"Setting XOi job {existingJobId} owner to {ownerEmail}");

                    var updateResult = await xoiOp.UpdateJobAsync(jobData, existingJobId);

                    // A rejected mutation used to be discarded here, so a failed assignee
                    // push logged the same success line as a working one.
                    if (updateResult?.jobResponseResult != JobResponseResult.Success)
                    {
                        log.LogError($"XOi updateJob failed for job {existingJobId} — assignees not applied: {updateResult?.Message ?? "no response"}");
                        return;
                    }

                    log.LogInformation("✔ Copied job details and set XOi job owner for secondary booking");
                    return;
                }

                return;
            }

            // 2️⃣ Create new job
            XOiToBookableResourceData xData = null;

            try
            {
                var handler = new XOiToBookableResourceDataHandler(log);
                xData = await handler.HandleXOiToBookableResourceDataAsync(
                    operationType,
                    jobData,
                    bookingId,
                    bookingJobId
                );

                // 3️⃣ Store XOi job ID on parent entity for reuse by subsequent bookings.
                // This also replaces the claim marker, which releases any waiting messages.
                if (!string.IsNullOrEmpty(xData?.XOiVisionJobId))
                {
                    if (isWorkOrder)
                        await WorkOrderOperation.UpdateXOiJobIdOnWorkOrderAsync(jobData.WorkOrderId, xData.XOiVisionJobId);
                    else if (isProject)
                        await ProjectOperation.UpdateXOiJobIdOnProjectAsync(jobData.ProjectId, xData.XOiVisionJobId);
                }
            }
            finally
            {
                // No job came back (createJob failed), so give the claim up rather than make
                // the next message wait for it to go stale. When a job ID did come back the
                // marker is left alone — it has been, or must be, overwritten by that ID.
                if (claim?.Acquired == true && string.IsNullOrEmpty(xData?.XOiVisionJobId))
                    await XOiJobClaimOperation.ReleaseAsync(log, claim);
            }

            log.LogInformation("Create integration logs");
            await IntegrationLogOperation.CreateLogAsync(bookingId, xData);

            log.LogInformation("XoiToCEWorkOrderJobShare completed");
        }

        // Fetches the XOi job once per run and hands the same result to every caller.
        private sealed class XOiJobCache
        {
            private readonly XOiOperation _xoiOp;
            private readonly string _jobId;
            private Task<XOiJobInfo> _job;

            public XOiJobCache(XOiOperation xoiOp, string jobId)
            {
                _xoiOp = xoiOp;
                _jobId = jobId;
            }

            public Task<XOiJobInfo> GetAsync() => _job ??= _xoiOp.GetJobAsync(_jobId);
        }

        // Read fresh on every call, like ExcludedWorkflowNames, so the app setting can be
        // flipped without a redeploy. Absent or any value other than "true" means off.
        private static bool IsWorkOrderOwnerBackfillEnabled()
        {
            return string.Equals(
                Environment.GetEnvironmentVariable(
                    "EnableWorkOrderOwnerBackfill",
                    EnvironmentVariableTarget.Process),
                "true",
                StringComparison.OrdinalIgnoreCase);
        }
    }
}
