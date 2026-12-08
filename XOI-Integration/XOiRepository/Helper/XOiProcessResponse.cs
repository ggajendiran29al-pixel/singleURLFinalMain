using GraphQL;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using XOI_Integration.DataModels.Enums;
using XOI_Integration.DataverseRepository.Operations;
using XOI_Integration.XOiRepository.XOiDataModels;

namespace XOI_Integration.XOiRepository.Helper
{
    public static class XOiProcessResponse
    {
        // ---------------------------------------------------------
        // BUILD BOOKABLE RESOURCE DATA (USED IN CREATE & UPDATE)
        // ---------------------------------------------------------
        public static XOiToBookableResourceData BuildXOiToBookableResourceData(
            ILogger log,
            OperationType operationType,
            GraphQLResponse<XOiCRUDResponse> response)
        {
            var result = new XOiToBookableResourceData
            {
                operationType = operationType
            };

            try
            {
                if (response == null)
                {
                    result.jobResponseResult = JobResponseResult.Failure;
                    result.Message = "Null response.";
                    return result;
                }

                if (response.Errors != null && response.Errors.Any())
                {
                    string err = response.Errors.First().Message;
                    result.jobResponseResult = JobResponseResult.Failure;
                    result.Message = err;
                    return result;
                }

                var node = operationType switch
                {
                    OperationType.Create => response.Data?.CreateJob,
                    OperationType.Update => response.Data?.UpdateJob,
                    _ => null
                };

                if (node == null)
                {
                    result.jobResponseResult = JobResponseResult.Failure;
                    result.Message = "Missing job data.";
                    return result;
                }
                var job = node.Job;
                if (job == null)
                {
                    log.LogError("XOi API returned null job object.");

                    result.jobResponseResult = JobResponseResult.Failure;
                    result.Message = "Job block missing from API response.";

                    return result;
                }

                // SUCCESS
                result.jobResponseResult = JobResponseResult.Success;
                result.Message = "OK";

                // JOB ID
                if (string.IsNullOrEmpty(job.Id))
                {
                    log.LogError("XOi API returned job without ID.");

                    result.jobResponseResult = JobResponseResult.Failure;
                    result.Message = "XOi Vision Job ID was not returned by API.";

                    return result;
                }

                result.XOiVisionJobId = job.Id;

                // WEB VIEW URL
                result.XoiVisionWebURL = job.DeepLinks?.VisionWeb?.ViewJob?.Url;

                // PUBLIC SHARE URL
                result.XoiVisionJobShareURL = node.AdditionalActionsResults?.CreatePublicShare?.ShareLink;

                // CONTRIBUTION URL (CORRECT WORKING VERSION)
                result.ContributeToJobUrl =
    job.DeepLinks?.VisionMobile?.ContributeToJob?.Url
    ?? job.DeepLinks?.ContributeToJob?.Url;
                //result.ContributeToJobUrl = job.DeepLinks?.ContributeToJob?.Url;

                // 03042026 Reverted: XoiVisionJobURL must be the mobile deep-link (xoi-vision://); VisionWeb.ViewJob.Url goes to webjoburl not here
                result.XoiVisionJobURL = job.DeepLinks?.VisionMobile?.EditJob?.Url;

                return result;
            }
            catch (Exception ex)
            {
                result.jobResponseResult = JobResponseResult.Failure;
                result.Message = ex.Message;
                return result;
            }
        }

        // ---------------------------------------------------------
        // BUILD JOB INFO
        // ---------------------------------------------------------
        public static XOiJobInfo BuildXOiJobInfoData(
            ILogger log,
            GraphQLResponse<XOiCRUDResponse> response)
        {
            var result = new XOiJobInfo();

            try
            {
                var job = response.Data?.GetJob?.Job;
                if (job == null)
                    return result;

                result.CustomerName = job.CustomerName;
                result.OrderNumber = job.WorkOrderNumber;
                result.AssigneeIds = job.AssigneeIds;

                // The same deep links createJob returns; used to rebuild a booking's
                // links when no booking on the job holds them. Mapped the same way as
                // BuildXOiToBookableResourceData: mobile editJob -> joburl, web viewJob -> webjoburl.
                result.VisionMobileUrl = job.DeepLinks?.VisionMobile?.EditJob?.Url;
                result.VisionWebUrl = job.DeepLinks?.VisionWeb?.ViewJob?.Url;

                return result;
            }
            catch
            {
                return result;
            }
        }

        // ---------------------------------------------------------
        // BUILD CUSTOMER ASSET DATA
        // ---------------------------------------------------------
        public static async Task<List<XOiToCustomerAssetData>> BuildXOiToCustomerAssetData(
            ILogger log,
            GraphQLResponse<XOiJobSummaryResponse> response)
        {
            var list = new List<XOiToCustomerAssetData>();

            try
            {
                var summary = response.Data?.GetJobSummary?.JobSummary;
                if (summary?.Documentation == null)
                    return list;

                foreach (var doc in summary.Documentation)
                {
                    if (IsWorkflowExcludedFromSync(doc.WorkflowName))
                    {
                        var message = $"Workflow '{doc.WorkflowName}' excluded from FS asset sync per ExcludedWorkflowNames configuration.";
                        log.LogInformation(message);
                        await IntegrationLogOperation.CreateAssetsLogAsync(summary.JobId, JobResponseResult.Success, OperationType.WorkflowExcluded, message);
                        continue;
                    }

                    list.Add(new XOiToCustomerAssetData
                    {
                        Make = doc.DerivedData?.Make,
                        Model = doc.DerivedData?.Model,
                        Serial = doc.DerivedData?.Serial,
                        Transcript = doc.DerivedData?.Transcript
                    });
                }

                return list;
            }
            catch
            {
                return list;
            }
        }

        // ---------------------------------------------------------
        // BUILD WORK SUMMARY NOTE
        // ---------------------------------------------------------
        public static async Task<XOiWorkSummaryToBookableResourceData> BuildXOiWorkSummaryToBookableResourceData(
            ILogger log,
            GraphQLResponse<XOiJobSummaryResponse> response,
            string workflowJobId)
        {
            try
            {
                var summary = response.Data?.GetJobSummary?.JobSummary;
                if (summary?.Documentation == null)
                    return null;

                // The job summary can list documentation for every workflow on the job.
                // Taking the first entry gave the second workflow the first one's summary,
                // so prefer the entry for the workflow this webhook is about.
                var doc = (string.IsNullOrEmpty(workflowJobId)
                              ? null
                              : summary.Documentation.FirstOrDefault(d =>
                                  string.Equals(d?.WorkflowJobId, workflowJobId, StringComparison.OrdinalIgnoreCase)))
                          ?? summary.Documentation.FirstOrDefault();

                log.LogInformation(
                    $"Job summary has {summary.Documentation.Count} documentation entr(y/ies) " +
                    $"[{string.Join(", ", summary.Documentation.Select(d => $"{d?.WorkflowName}/{d?.WorkflowJobId ?? "no id"}"))}]; " +
                    $"using {doc?.WorkflowJobId ?? "first entry"} for workflowJobId {workflowJobId ?? "none"}.");
                var assignee = summary.Assignees?.FirstOrDefault();

                if (doc != null && IsWorkflowExcludedFromSync(doc.WorkflowName))
                {
                    var message = $"Workflow '{doc.WorkflowName}' excluded from FS booking note sync per ExcludedWorkflowNames configuration.";
                    log.LogInformation(message);
                    await IntegrationLogOperation.CreateAssetsLogAsync(summary.JobId, JobResponseResult.Success, OperationType.WorkflowExcluded, message);
                    log.LogInformation("Finish building XOi Work Summary data into a bookable resource data - no eligible workflows to sync");
                    return null;
                }

                return new XOiWorkSummaryToBookableResourceData
                {
                    WorkflowName = doc?.WorkflowName,
                    CompleteDate = DateTime.Now.ToString("MM/dd/yyyy"),
                    WorkSummary = doc?.WorkSummary?.SummaryText ?? "WO Summary is empty",
                    WorkflowId = workflowJobId,
                    UserInitial = $"{assignee?.GivenName} {assignee?.FamilyName}",
                    // 03042026 Populate assignee email for booking matching by technician
                    AssigneeEmail = assignee?.Email
                };
            }
            catch
            {
                return null;
            }
        }

        private static bool IsWorkflowExcludedFromSync(string workflowName)
        {
            var excludedWorkflowNames = Environment.GetEnvironmentVariable("ExcludedWorkflowNames", EnvironmentVariableTarget.Process)
                ?.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.Trim())
                ?? Enumerable.Empty<string>();

            return excludedWorkflowNames.Any(excluded => string.Equals(excluded, workflowName, StringComparison.OrdinalIgnoreCase));
        }
    }
}
