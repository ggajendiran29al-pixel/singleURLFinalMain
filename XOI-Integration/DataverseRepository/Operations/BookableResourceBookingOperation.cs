using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using XOI_Integration.DataModels;
using XOI_Integration.DataverseRepository.Provider;
using XOI_Integration.XOiRepository.XOiDataModels;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;


namespace XOI_Integration.DataverseRepository.Operations
{
    public static class BookableResourceBookingOperation
    {
        // =========================================================
        // CORE UPDATE (From full XOi object)
        // =========================================================
        public static async Task UpdateBookableResourceBookingAsync(Guid id, XOiToBookableResourceData x)
        {
            Entity entity = new Entity("bookableresourcebooking") { Id = id };

            // Only write values XOi actually returned. updateJob never returns a public
            // share link, so writing every field used to wipe the booking's existing share
            // URL (and any link XOi left out) — and later bookings then copied the blanks.
            SetIfPresent(entity, "sisps_xoi_vision_jobid", x.XOiVisionJobId);
            SetIfPresent(entity, "sisps_xoi_vision_joburl", x.XoiVisionJobURL);
            SetIfPresent(entity, "sisps_xoi_vision_jobshareurl", x.XoiVisionJobShareURL);

            // 03042026 Always use VisionWeb.ViewJob URL for webjoburl — ContributeToJob URL belongs to a different field and must not go here
            SetIfPresent(entity, "sisps_xoi_vision_webjoburl", x.XoiVisionWebURL);

            if (entity.Attributes.Count == 0)
                return;

            await DataverseApi.Instance.UpdateAsync(entity);
        }

        private static void SetIfPresent(Entity entity, string field, string value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                entity[field] = value;
        }
        //Hash
        private static string ComputeHash(string input)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var bytes = System.Text.Encoding.UTF8.GetBytes(input ?? "");
            return Convert.ToHexString(sha.ComputeHash(bytes));
        }

        // =========================================================
        // UPDATE JOB ID ON WORK ORDER 
        // =========================================================
        public static async Task UpdateXOiJobIdOnWorkOrderAsync(Guid workOrderId, string xOiJobId)
        {
            if (workOrderId == Guid.Empty || string.IsNullOrEmpty(xOiJobId))
                return;

            Entity wo = new Entity("msdyn_workorder") { Id = workOrderId };
            wo["acl_xoi_vision_jobid"] = xOiJobId;

            await Task.Run(() => DataverseApi.Instance.Update(wo));
        }
        // =========================================================
        // UPDATE WORKFLOW JOB ID ON BOOKING
        // =========================================================
        public static async Task UpdateWorkflowJobIdOnBookingAsync(Guid bookingId, string workflowJobId)
        {
            if (bookingId == Guid.Empty || string.IsNullOrEmpty(workflowJobId))
                return;

            Entity entity = new Entity("bookableresourcebooking")
            {
                Id = bookingId
            };

            // Save workflowJobId to custom field
            entity["acl_xoi_workflowjobid"] = workflowJobId;

            await DataverseApi.Instance.UpdateAsync(entity);
        }


        // =========================================================
        // UPDATE JOB ID ON BOOKING — FULL OBJECT 
        // =========================================================
        public static async Task UpdateXOiJobIdOnBookingAsync(Guid bookingId, XOiToBookableResourceData x)
        {
            if (bookingId == Guid.Empty || x == null)
                return;

            string finalUrl =
                !string.IsNullOrEmpty(x.ContributeToJobUrl)
                    ? x.ContributeToJobUrl
                    : x.XoiVisionWebURL;

            Entity entity = new Entity("bookableresourcebooking")
            {
                Id = bookingId,
                ["sisps_xoi_vision_jobid"] = x.XOiVisionJobId,
                ["sisps_xoi_vision_webjoburl"] = finalUrl,
                ["sisps_xoi_vision_joburl"] = x.XoiVisionJobURL,
                ["sisps_xoi_vision_jobshareurl"] = x.XoiVisionJobShareURL
            };

            await DataverseApi.Instance.UpdateAsync(entity);
        }

        // =========================================================
        // UPDATE JOB ID ON BOOKING — STRING VERSION
        // =========================================================
        public static async Task UpdateXOiJobIdOnBookingAsync(Guid bookingId, string jobId)
        {
            if (bookingId == Guid.Empty || string.IsNullOrEmpty(jobId))
                return;

            Entity entity = new Entity("bookableresourcebooking") { Id = bookingId };
            entity["sisps_xoi_vision_jobid"] = jobId;

            await DataverseApi.Instance.UpdateAsync(entity);
        }


        // =========================================================
        // GET WEB URL
        // =========================================================
        public static async Task<string> GetWebJobUrlAsync(Guid bookingId)
        {
            var entity = await Task.Run(() =>
                DataverseApi.Instance.Retrieve(
                    "bookableresourcebooking",
                    bookingId,
                    new ColumnSet("sisps_xoi_vision_webjoburl")
                ));

            return entity?.GetAttributeValue<string>("sisps_xoi_vision_webjoburl");
        }

        // =========================================================
        // UPDATE WEB URL
        // =========================================================
        public static async Task UpdateWebJobUrlOnBookingAsync(Guid bookingId, string jobId)
        {
            if (bookingId == Guid.Empty || string.IsNullOrEmpty(jobId))
                return;

            string finalUrl =
                jobId.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? jobId
                    : $"https://visionweb.xoi.io/jobactivity/{jobId}";

            Entity entity = new Entity("bookableresourcebooking") { Id = bookingId };
            entity["sisps_xoi_vision_webjoburl"] = finalUrl;

            await DataverseApi.Instance.UpdateAsync(entity);
        }

        // =========================================================
        // UPDATE SHARE URL
        // =========================================================
        public static async Task UpdateJobShareUrlOnBookingAsync(Guid bookingId, string shareUrl)
        {
            if (bookingId == Guid.Empty || string.IsNullOrEmpty(shareUrl))
                return;

            Entity entity = new Entity("bookableresourcebooking") { Id = bookingId };
            entity["sisps_xoi_vision_jobshareurl"] = shareUrl;

            await DataverseApi.Instance.UpdateAsync(entity);
        }

        // =========================================================
        // PRIMARY JOB ID RESOLUTION
        // =========================================================
        public static async Task<string> GetXOiJobIdAsync(Guid bookingId)
        {
            var booking = await Task.Run(() =>
                DataverseApi.Instance.Retrieve(
                    "bookableresourcebooking",
                    bookingId,
                    new ColumnSet("sisps_xoi_vision_jobid", "msdyn_workorder")
                ));

            if (booking.Contains("sisps_xoi_vision_jobid"))
                return (string)booking["sisps_xoi_vision_jobid"];

            if (booking.Contains("msdyn_workorder"))
            {
                Guid woId = booking.GetAttributeValue<EntityReference>("msdyn_workorder").Id;

                var workOrder = await Task.Run(() =>
                    DataverseApi.Instance.Retrieve(
                        "msdyn_workorder",
                        woId,
                        new ColumnSet("acl_xoi_vision_jobid")
                    ));

                // A PENDING claim marker means a job is being created, not that one exists
                string woJobId = XOiJobClaimOperation.RealJobIdOrNull(
                    workOrder?.GetAttributeValue<string>("acl_xoi_vision_jobid"));

                if (woJobId != null)
                    return woJobId;
            }

            return null;
        }

        // =========================================================
        // GET NOTES FOR THIS SPECIFIC BOOKING (NEW FIX)
        // =========================================================
        public static async Task<List<BookableResourceBookingNote>> GetNotesForBookingAsync(Guid bookingId)
        {
            QueryExpression query = new QueryExpression("msdyn_bookableresourcebookingquicknote")
            {
                ColumnSet = new ColumnSet("msdyn_text", "acl_xoisummaryhash"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression(
                            "msdyn_quicknote_lookup_entity",
                            ConditionOperator.Equal,
                            bookingId
                        )
                    }
                }
            };

            var result = await DataverseApi.Instance.RetrieveMultipleAsync(query);
            return result.Entities.Select(e => new BookableResourceBookingNote
            {
                Note = e.GetAttributeValue<string>("msdyn_text"),
                Hash = e.GetAttributeValue<string>("acl_xoisummaryhash"),
                NoteId = e.Id
            }).ToList();
        }

        // =========================================================
        // NOTE CREATION
        // =========================================================
        // 03042026 Restored original signature — workflowJobId lookup is reliable because
        // XoiToCeUpdateBooking step 4 always writes workflowJobId to the correct booking
        // (resolved via email match) BEFORE this method is called
        public static async Task CreateBookableResourceBookingNoteAsync(
    ILogger log,
    XOiWorkSummaryToBookableResourceData summary,
    string jobId,
    Guid bookingId)
        {
            if (summary == null)
            {
                log.LogInformation("No eligible workflow summary to sync - skipping booking note creation");
                return;
            }

            log.LogInformation("Start creating notes (workflow-specific)");

            Guid currentBookingId = bookingId;

            if (currentBookingId == Guid.Empty)
            {
                log.LogWarning("No booking resolved — skipping note.");
                return;
            }

            string shareLink = await GetBookableResourceBookingCustomerJobShareLinkAsync(currentBookingId);

            var tech = GetTechnicianInfoFromBooking(currentBookingId);
            var techName = tech.FullName ?? summary.UserInitial;
            log.LogInformation($"Technician for booking {currentBookingId}: {techName} (UserId: {tech.UserId})");

            string noteText = $"[{summary.WorkflowName}] Summary from ({techName}): {summary.WorkSummary}"
                              + Environment.NewLine
                              + shareLink;

            // Create-or-update per workflow: one note per workflow per booking.
            // Exact same text → skip; same workflow with changed text (technician edited
            // the summary in XOi) → update that note in place; otherwise create.
            // Append-only + exact-hash dedup produced duplicates whenever the summary
            // evolved or two webhook retries raced — update-in-place removes both modes.
            //
            // Notes are matched by WORKFLOW JOB ID, not workflow name. Two runs of the same
            // XOi workflow template on one booking share a name, so name matching made the
            // second workflow overwrite the first one's note. acl_xoisummaryhash now holds a
            // key derived from the workflow job ID (see WorkflowNoteKey); notes written
            // before this change still hold a hash of their text and are matched by name
            // once, then stamped with their workflow's key.
            string workflowKey = WorkflowNoteKey(summary.WorkflowId);
            var existingNotes = await GetNotesForBookingAsync(currentBookingId);

            log.LogInformation(
                $"Booking {currentBookingId} has {existingNotes.Count} note(s); " +
                $"{existingNotes.Count(n => IsWorkflowNoteKey(n.Hash))} keyed by workflow. " +
                $"Looking for workflowJobId {summary.WorkflowId ?? "none"} (key {workflowKey ?? "none"}).");

            // Each note's stored key as read back. If a key written earlier shows here as
            // a plain hash, something else in Dataverse rewrote acl_xoisummaryhash.
            foreach (var n in existingNotes)
            {
                string preview = n.Note == null ? "" : n.Note.Substring(0, Math.Min(60, n.Note.Length)).Replace("\n", " ");
                log.LogInformation($"  Note {n.NoteId}: key '{n.Hash ?? "null"}', text '{preview}'");
            }

            // 1. This workflow already has its own note
            var workflowNote = workflowKey == null
                ? null
                : existingNotes.FirstOrDefault(n => string.Equals(n.Hash, workflowKey, StringComparison.Ordinal));

            if (workflowNote != null)
            {
                if (string.Equals(workflowNote.Note, noteText, StringComparison.Ordinal))
                {
                    log.LogInformation($"Note {workflowNote.NoteId} for workflowJobId {summary.WorkflowId} is unchanged — skipped.");
                    return;
                }

                await UpdateNoteAsync(workflowNote.NoteId, noteText, workflowKey);
                log.LogInformation($"Note {workflowNote.NoteId} for workflowJobId {summary.WorkflowId} updated in place (summary changed) on booking {currentBookingId}");
                return;
            }

            // 2. A note written before workflow keys existed, for a workflow of this name.
            //    Claim it for this workflow so it is matched by key from now on.
            string workflowPrefix = $"[{summary.WorkflowName}]";
            var legacyNote = existingNotes.FirstOrDefault(n =>
                !IsWorkflowNoteKey(n.Hash) &&
                !string.IsNullOrEmpty(n.Note) &&
                n.Note.StartsWith(workflowPrefix, StringComparison.OrdinalIgnoreCase));

            if (legacyNote != null)
            {
                await UpdateNoteAsync(legacyNote.NoteId, noteText, workflowKey ?? ComputeHash(noteText));
                log.LogInformation($"Legacy note {legacyNote.NoteId} ('{summary.WorkflowName}') claimed for workflowJobId {summary.WorkflowId} and updated on booking {currentBookingId}");
                return;
            }

            // 3. First note for this workflow on this booking
            Entity note = new Entity("msdyn_bookableresourcebookingquicknote")
            {
                ["msdyn_quicknote_lookup_entity"] = new EntityReference("bookableresourcebooking", currentBookingId),
                ["msdyn_text"] = noteText,
                ["acl_xoisummaryhash"] = workflowKey ?? ComputeHash(noteText)
            };

            if (tech.UserId.HasValue && tech.UserId.Value != Guid.Empty)
            {
                note["ownerid"] = new EntityReference("systemuser", tech.UserId.Value);
            }

            await DataverseApi.Instance.CreateAsync(note);

            log.LogInformation($"Note created for workflowJobId {summary.WorkflowId} on booking {currentBookingId}");
        }

        // acl_xoisummaryhash holds this key for notes written by the workflow-keyed logic.
        // "wf:" + 61 hex chars = 64 characters, the same length as the SHA-256 text hashes
        // already stored there, so it fits the existing column. Those text hashes are pure
        // upper-case hex and never contain ':', which is how the two kinds are told apart.
        private const string WorkflowNoteKeyPrefix = "wf:";

        private static string WorkflowNoteKey(string workflowJobId) =>
            string.IsNullOrWhiteSpace(workflowJobId)
                ? null
                : WorkflowNoteKeyPrefix + ComputeHash(workflowJobId.Trim()).Substring(0, 61);

        private static bool IsWorkflowNoteKey(string value) =>
            value != null && value.StartsWith(WorkflowNoteKeyPrefix, StringComparison.Ordinal);

        private static async Task UpdateNoteAsync(Guid noteId, string text, string key)
        {
            Entity update = new Entity("msdyn_bookableresourcebookingquicknote", noteId)
            {
                ["msdyn_text"] = text,
                ["acl_xoisummaryhash"] = key
            };

            await DataverseApi.Instance.UpdateAsync(update);
        }

        /*  public static async Task CreateBookableResourceBookingNoteAsync(
        ILogger log,
        XOiWorkSummaryToBookableResourceData summary,
        string jobId)
          {
              log.LogInformation("Start creating notes");

              //  Determine the CURRENT booking based on workflow event
              // The webhook ALWAYS contains exactly ONE booking associated with the job summary.
              Guid currentBookingId = await GetBookableResourceBookingIdAsync(jobId);


              if (currentBookingId == Guid.Empty)
              {
                  log.LogWarning("No matching booking found for workflowJobId — note skipped.");
                  return;
              }

              if (currentBookingId == Guid.Empty)
              {
                  log.LogWarning("No BRB found for JobId, note not created.");
                  return;
              }

              //  Only load existing notes for THIS ONE booking
              var existingNotes = await GetBookableResourceBookingNotesForSingleBooking(currentBookingId);

              string shareLink = await GetBookableResourceBookingCustomerJobShareLinkAsync(currentBookingId);

              string noteText =
                  $"[{summary.WorkflowName}] Summary from ({summary.UserInitial}): {summary.WorkSummary}"
                  + Environment.NewLine
                  + shareLink;

              // Check duplicate for this booking only
              if (existingNotes.Any(n => NoteEquals(n.Note, noteText)))
              {
                  log.LogInformation($"Skipping duplicate note for booking {currentBookingId}");
                  return;
              }

              //  Create note ONLY for current booking
              Entity note = new Entity("msdyn_bookableresourcebookingquicknote")
              {
                  ["msdyn_quicknote_lookup_entity"] =
                      new EntityReference("bookableresourcebooking", currentBookingId),

                  ["msdyn_text"] = noteText
              };

              await DataverseApi.Instance.CreateAsync(note);
              log.LogInformation($"Note created for booking {currentBookingId}");

              log.LogInformation("Finish creating Bookable Resource Booking Notes");
          }*/
        public static async Task<List<BookableResourceBookingNote>> GetBookableResourceBookingNotesForSingleBooking(Guid bookingId)
        {
            QueryExpression query = new QueryExpression("msdyn_bookableresourcebookingquicknote")
            {
                ColumnSet = new ColumnSet("msdyn_text"),
                Criteria = new FilterExpression
                {
                    Conditions =
            {
                new ConditionExpression("msdyn_quicknote_lookup_entity", ConditionOperator.Equal, bookingId)
            }
                }
            };

            var result = await DataverseApi.Instance.RetrieveMultipleAsync(query);

            return result.Entities.Select(e => new BookableResourceBookingNote
            {
                Note = e.GetAttributeValue<string>("msdyn_text"),
                NoteId = e.Id
            }).ToList();
        }


        // =========================================================
        // GET ALL NOTES FOR JOB (unchanged)
        // =========================================================
        public static async Task<List<BookableResourceBookingNote>> GetBookableResourceBookingNotes(string jobId)
        {
            var bookingIds = await GetBookableResourceBookingIdsAsync(jobId);
            List<BookableResourceBookingNote> notes = new();

            foreach (var bookingId in bookingIds)
            {
                QueryExpression query = new QueryExpression("msdyn_bookableresourcebookingquicknote")
                {
                    ColumnSet = new ColumnSet("msdyn_text"),
                    Criteria = new FilterExpression
                    {
                        Conditions =
                        {
                            new ConditionExpression("msdyn_quicknote_lookup_entity", ConditionOperator.Equal, bookingId)
                        }
                    }
                };

                var result = await DataverseApi.Instance.RetrieveMultipleAsync(query);

                notes.AddRange(
                    result.Entities.Select(e => new BookableResourceBookingNote
                    {
                        Note = e.GetAttributeValue<string>("msdyn_text"),
                        NoteId = e.Id
                    }));
            }

            return notes;
        }

        // =========================================================
        // COPY JOB DETAILS ACROSS BOOKINGS
        // =========================================================
        // Gives the current booking the job's ID and links.
        //
        // It used to copy blindly from the job's OLDEST booking: when that booking had
        // no deep link, every later booking copied the blanks (overwriting anything they
        // had), and the oldest booking could never repair itself. Now:
        //   - each link comes from the oldest booking that actually HAS it;
        //   - if no booking has the deep links, they are rebuilt from XOi getJob;
        //   - a value is never replaced by a blank;
        //   - only changed fields are written (an Update re-fires the Booking Update
        //     plugin, so writing unchanged values would re-queue this function).
        // XOi only returns the public share link from createJob, so a share link no
        // booking holds cannot be rebuilt — that is logged.
        private const string JobIdField = "sisps_xoi_vision_jobid";
        private const string JobUrlField = "sisps_xoi_vision_joburl";
        private const string WebJobUrlField = "sisps_xoi_vision_webjoburl";
        private const string ShareUrlField = "sisps_xoi_vision_jobshareurl";

        public static async Task CopyJobDetailsToCurrentAsync(
            ILogger log,
            Guid currentBookingId,
            string jobId,
            Func<Task<XOiJobInfo>> getXOiJob)
        {
            var linkColumns = new ColumnSet(JobIdField, JobUrlField, WebJobUrlField, ShareUrlField);

            var current = await Task.Run(() =>
                DataverseApi.Instance.Retrieve("bookableresourcebooking", currentBookingId, linkColumns));

            var query = new QueryExpression("bookableresourcebooking")
            {
                ColumnSet = linkColumns,
                Criteria = new FilterExpression
                {
                    Conditions = { new ConditionExpression(JobIdField, ConditionOperator.Equal, jobId) }
                },
                Orders = { new OrderExpression("createdon", OrderType.Ascending) }
            };

            List<Entity> jobBookings = (await DataverseApi.Instance.RetrieveMultipleAsync(query)).Entities.ToList();
            List<Entity> others = jobBookings.Where(b => b.Id != currentBookingId).ToList();

            string Value(Entity e, string field) => e?.GetAttributeValue<string>(field);
            bool Has(Entity e, string field) => !string.IsNullOrWhiteSpace(Value(e, field));

            // Job-level links are the same for every booking: keep the current booking's own
            // value, otherwise take the oldest other booking's.
            string webUrl = Has(current, WebJobUrlField)
                ? Value(current, WebJobUrlField)
                : Value(others.FirstOrDefault(b => Has(b, WebJobUrlField)), WebJobUrlField);

            string shareUrl = Has(current, ShareUrlField)
                ? Value(current, ShareUrlField)
                : Value(others.FirstOrDefault(b => Has(b, ShareUrlField)), ShareUrlField);

            // The mobile job URL carries the job owner in its payload, so it is per booking.
            // As before, a booking takes the oldest linked booking's URL with its own owner
            // swapped in — unless it IS that oldest linked booking, which keeps its own.
            string jobUrl;
            string jobUrlSource;
            Entity linkedSource = jobBookings.FirstOrDefault(b => Has(b, JobUrlField));

            if (linkedSource != null && linkedSource.Id == currentBookingId)
            {
                jobUrl = Value(current, JobUrlField);
                jobUrlSource = "own";
            }
            else if (linkedSource != null)
            {
                jobUrl = ReplaceOwnerInVisionJobUrl(Value(linkedSource, JobUrlField), currentBookingId);
                jobUrlSource = $"booking {linkedSource.Id}";
            }
            else if (Has(current, JobUrlField))
            {
                // Current booking not yet tagged with this job ID but already linked
                jobUrl = Value(current, JobUrlField);
                jobUrlSource = "own";
            }
            else
            {
                jobUrl = null;
                jobUrlSource = "none";
            }

            // No booking on the job holds the deep links — rebuild them from XOi
            if (string.IsNullOrWhiteSpace(jobUrl) || string.IsNullOrWhiteSpace(webUrl))
            {
                log.LogWarning(
                    $"No booking on XOi job {jobId} holds " +
                    $"{(string.IsNullOrWhiteSpace(jobUrl) ? "the mobile job URL" : "")}" +
                    $"{(string.IsNullOrWhiteSpace(jobUrl) && string.IsNullOrWhiteSpace(webUrl) ? " or " : "")}" +
                    $"{(string.IsNullOrWhiteSpace(webUrl) ? "the web job URL" : "")} — fetching deep links from XOi.");

                XOiJobInfo xoiJob = null;
                try
                {
                    xoiJob = await getXOiJob();
                }
                catch (Exception ex)
                {
                    log.LogError(ex, $"Fetching deep links from XOi for job {jobId} failed.");
                }

                if (string.IsNullOrWhiteSpace(jobUrl) && !string.IsNullOrWhiteSpace(xoiJob?.VisionMobileUrl))
                {
                    jobUrl = ReplaceOwnerInVisionJobUrl(xoiJob.VisionMobileUrl, currentBookingId);
                    jobUrlSource = "XOi getJob";
                }

                if (string.IsNullOrWhiteSpace(webUrl))
                    webUrl = xoiJob?.VisionWebUrl;
            }

            if (string.IsNullOrWhiteSpace(shareUrl))
                log.LogWarning($"No booking on XOi job {jobId} holds a public share link, and XOi only returns it when the job is created — booking {currentBookingId} will have no share link.");

            // Write only what is new or different, and never a blank
            var update = new Entity("bookableresourcebooking", currentBookingId);
            var changed = new List<string>();

            void SetIfChanged(string field, string value)
            {
                if (!string.IsNullOrWhiteSpace(value) &&
                    !string.Equals(Value(current, field), value, StringComparison.Ordinal))
                {
                    update[field] = value;
                    changed.Add(field);
                }
            }

            SetIfChanged(JobIdField, jobId);
            SetIfChanged(JobUrlField, jobUrl);
            SetIfChanged(WebJobUrlField, webUrl);
            SetIfChanged(ShareUrlField, shareUrl);

            log.LogInformation(
                $"Job links for booking {currentBookingId} (job {jobId}, {jobBookings.Count} booking(s) on job): " +
                $"jobUrl={(string.IsNullOrWhiteSpace(jobUrl) ? "MISSING" : "ok")} from {jobUrlSource}, " +
                $"webUrl={(string.IsNullOrWhiteSpace(webUrl) ? "MISSING" : "ok")}, " +
                $"shareUrl={(string.IsNullOrWhiteSpace(shareUrl) ? "MISSING" : "ok")}; " +
                $"{(changed.Count == 0 ? "nothing to write" : "writing " + string.Join(", ", changed))}.");

            if (changed.Count == 0)
                return;

            await DataverseApi.Instance.UpdateAsync(update);
        }

        // =========================================================
        // XOI JOB OWNER (acl_xoijobowner)
        // =========================================================
        // Returns the nominated owner's email, or null when the field is empty so the
        // caller can fall back to the booking's own technician. A resource with no
        // systemuser mapped also returns null rather than an empty owner.
        //
        // The plugin fires for whichever booking was edited, so a nomination found here
        // is the freshest statement of intent — it is read before the job-wide lookup
        // below, which avoids having to guess which of several nominations is newest.
        // The logger is optional so the deep-link rewrite can keep calling this without
        // one. Every branch returns null, and the three reasons are indistinguishable
        // from the outside, so each says which one it was.
        public static string GetXOiJobOwnerEmail(Guid bookingId, ILogger log = null)
        {
            var booking = DataverseApi.Instance.Retrieve(
                "bookableresourcebooking",
                bookingId,
                new ColumnSet("acl_xoijobowner")
            );

            if (!booking.Contains("acl_xoijobowner"))
            {
                log?.LogInformation($"Booking {bookingId} returned no acl_xoijobowner attribute — field unreadable or not on this record.");
                return null;
            }

            var ownerRef = booking.GetAttributeValue<EntityReference>("acl_xoijobowner");
            if (ownerRef == null)
            {
                log?.LogInformation($"Booking {bookingId} has no XOi Job Owner nominated.");
                return null;
            }

            log?.LogInformation($"Booking {bookingId} nominates XOi Job Owner resource {ownerRef.Id} ({ownerRef.Name ?? "unnamed"}).");

            string email = GetTechnicianInfoFromResource(ownerRef.Id).Email;

            if (string.IsNullOrWhiteSpace(email))
            {
                log?.LogWarning($"Nominated resource {ownerRef.Id} on booking {bookingId} resolves to no user email — falling back.");
                return null;
            }

            log?.LogInformation($"Booking {bookingId} nomination resolved to {email}.");
            return email;
        }

        // Job-wide owner resolution — the fallback used when the edited booking carries
        // no nomination of its own. A nomination made on one booking has to survive edits
        // to the others, so an unrelated change cannot push that booking's own technician
        // and silently revoke the nomination. This includes resource swaps: a nomination
        // is explicit and is not withdrawn when a booking's technician changes.
        //
        // Ordering here is only a deterministic pick among several standing nominations;
        // it is not "newest intent" — modifiedon is bumped by this integration's own
        // writes. The edited booking answering first is what makes intent unambiguous.
        public static async Task<string> GetXOiJobOwnerEmailForJobAsync(ILogger log, string jobId)
        {
            QueryExpression query = new QueryExpression("bookableresourcebooking")
            {
                ColumnSet = new ColumnSet("acl_xoijobowner"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("sisps_xoi_vision_jobid", ConditionOperator.Equal, jobId),
                        new ConditionExpression("acl_xoijobowner", ConditionOperator.NotNull)
                    }
                }
            };
            query.AddOrder("modifiedon", OrderType.Descending);

            var response = await DataverseApi.Instance.RetrieveMultipleAsync(query);

            var nominations = response.Entities
                .Select(e => e.GetAttributeValue<EntityReference>("acl_xoijobowner"))
                .Where(r => r != null)
                .ToList();

            if (nominations.Count == 0)
                return null;

            if (nominations.Select(r => r.Id).Distinct().Count() > 1)
            {
                log.LogWarning(
                    $"Job {jobId} has conflicting XOi Job Owner nominations across bookings — using the most recently modified one.");
            }

            string email = GetTechnicianInfoFromResource(nominations.First().Id).Email;

            if (string.IsNullOrWhiteSpace(email))
            {
                log.LogWarning(
                    $"Nominated XOi Job Owner for job {jobId} has no mapped user email — falling back to the first technician.");
                return null;
            }

            return email;
        }

        //Replace ONLY the owner in payload
        private static string ReplaceOwnerInVisionJobUrl(
     string jobUrl,
     Guid bookingId)
        {
            const string payloadKey = "?payload=";

            int payloadIndex =
                jobUrl.IndexOf(payloadKey, StringComparison.OrdinalIgnoreCase);

            if (payloadIndex < 0)
                return jobUrl;

            string baseUrl = jobUrl.Substring(0, payloadIndex);
            string encodedPayload =
                jobUrl.Substring(payloadIndex + payloadKey.Length);

            string jsonPayload =
                Uri.UnescapeDataString(encodedPayload);

            // A malformed payload used to throw here and fail the whole booking run.
            // Keep the URL as it is instead — it still opens the job.
            JObject payload;
            try
            {
                payload = JObject.Parse(jsonPayload);
            }
            catch (JsonException)
            {
                return jobUrl;
            }

            //to be removed Commented 22012026//string email = GetTechnicianEmailFromBooking(bookingId);
            // XOi Job Owner override: only the owner can close the job in XOi, so when the
            // dispatcher nominates a technician on acl_xoijobowner that resource owns the
            // job. Empty field falls back to the booking's own technician — the original
            // behaviour, where the first assigned technician stays the owner.
            string email = GetXOiJobOwnerEmail(bookingId)
                           ?? GetTechnicianInfoFromBooking(bookingId).Email;

            if (string.IsNullOrWhiteSpace(email))
                return jobUrl;

            string existingOwner = payload["owner"]?.ToString();

            // ✅ LOOP BREAK / IDEMPOTENCY
            if (string.Equals(existingOwner, email, StringComparison.OrdinalIgnoreCase))
                return jobUrl;

            // Replace ONLY owner
            payload["owner"] = email;

            string newJson = payload.ToString(Formatting.None);
            string newEncodedPayload =
                Uri.EscapeDataString(newJson);

            return $"{baseUrl}?payload={newEncodedPayload}";
        }


        //to be removed Commented 22012026//
        /*    //Resolve technician email
            private static string GetTechnicianEmailFromBooking(Guid bookingId)
            {
                // 1️⃣ Booking → Resource (correct logical name: resource)
                var booking = DataverseApi.Instance.Retrieve(
                    "bookableresourcebooking",
                    bookingId,
                    new ColumnSet("resource")
                );

                var resourceRef =
                    booking.GetAttributeValue<EntityReference>("resource");
                if (resourceRef == null)
                    return null;

                // 2️⃣ Resource → User
                var resource = DataverseApi.Instance.Retrieve(
                    "bookableresource",
                    resourceRef.Id,
                    new ColumnSet("userid")
                );

                var userRef =
                    resource.GetAttributeValue<EntityReference>("userid");
                if (userRef == null)
                    return null;

                // 3️⃣ User → Email
                var user = DataverseApi.Instance.Retrieve(
                    "systemuser",
                    userRef.Id,
                    new ColumnSet("internalemailaddress")
                );

                return user.GetAttributeValue<string>("internalemailaddress");
            }

    */


        // =========================================================
        // CUSTOMER JOB SHARE LINK
        // =========================================================
        public static async Task<string> GetBookableResourceBookingCustomerJobShareLinkAsync(Guid bookingId)
        {
            QueryExpression query = new QueryExpression("bookableresourcebooking")
            {
                ColumnSet = new ColumnSet("sisps_xoi_vision_jobshareurl"),
                Criteria = new FilterExpression
                {
                    Conditions =
                    {
                        new ConditionExpression("bookableresourcebookingid", ConditionOperator.Equal, bookingId)
                    }
                }
            };

            var response = await DataverseApi.Instance.RetrieveMultipleAsync(query);
            return response.Entities.FirstOrDefault()?.GetAttributeValue<string>("sisps_xoi_vision_jobshareurl");
        }

        //====Helper====

        //22012026
        private class TechnicianInfo
        {
            public Guid? UserId { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
        }
        private static TechnicianInfo GetTechnicianInfoFromBooking(Guid bookingId)
        {
            // Booking -> Resource
            var booking = DataverseApi.Instance.Retrieve(
                "bookableresourcebooking",
                bookingId,
                new ColumnSet("resource")
            );

            var resourceRef = booking.GetAttributeValue<EntityReference>("resource");
            if (resourceRef == null) return new TechnicianInfo();

            return GetTechnicianInfoFromResource(resourceRef.Id);
        }

        // Resolve technician details straight from a bookableresource — shared by the
        // booking-based lookup above and by the acl_xoijobowner override, which already
        // holds a bookableresource reference and has no booking to walk from.
        private static TechnicianInfo GetTechnicianInfoFromResource(Guid resourceId)
        {
            // Resource -> name + userid
            var resource = DataverseApi.Instance.Retrieve(
                "bookableresource",
                resourceId,
                new ColumnSet("name", "userid")
            );

            var resourceName = resource.GetAttributeValue<string>("name");
            var userRef = resource.GetAttributeValue<EntityReference>("userid");

            if (userRef == null)
            {
                // no user mapped, still can return resource name
                return new TechnicianInfo { FullName = resourceName };
            }

            // User -> fullname + email
            var user = DataverseApi.Instance.Retrieve(
                "systemuser",
                userRef.Id,
                new ColumnSet("fullname", "internalemailaddress")
            );

            return new TechnicianInfo
            {
                UserId = userRef.Id,
                FullName = !string.IsNullOrWhiteSpace(resourceName)
                            ? resourceName
                            : user.GetAttributeValue<string>("fullname"),
                Email = user.GetAttributeValue<string>("internalemailaddress")
            };
        }


        // =========================================================
        // GET ALL BOOKING IDs FOR ONE JOB
        // =========================================================
        public static async Task<List<Guid>> GetBookableResourceBookingIdsAsync(string jobId)
              {
                  QueryExpression query = new QueryExpression("bookableresourcebooking")
                  {
                      ColumnSet = new ColumnSet("bookableresourcebookingid"),
                      Criteria = new FilterExpression
                      {
                          Conditions =
                          {
                              new ConditionExpression("sisps_xoi_vision_jobid", ConditionOperator.Equal, jobId)
                          }
                      },
                      // Unordered, this returned a different "first booking" run to run,
                      // which made the no-nomination fallback nondeterministic.
                      Orders =
                      {
                          new OrderExpression("createdon", OrderType.Ascending)
                      }
                  };

                  var response = await DataverseApi.Instance.RetrieveMultipleAsync(query);

                  return response.Entities
                      .Select(e => e.GetAttributeValue<Guid>("bookableresourcebookingid"))
                      .ToList();
              }
       

        public static async Task<Guid> GetBookableResourceBookingIdAsync(string jobId)
        {
            var list = await GetBookableResourceBookingIdsAsync(jobId);
            return list.FirstOrDefault();
        }

        // =========================================================
        // NOTE TEXT CLEAN COMPARISON
        // =========================================================
        public static bool NoteEquals(string a, string b)
        {
            a = a?.Trim().Replace("\r", "").Replace("\n", "");
            b = b?.Trim().Replace("\r", "").Replace("\n", "");
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        public static async Task<Guid> GetBookingIdByWorkflowJobIdAsync(string workflowJobId)
        {
            if (string.IsNullOrWhiteSpace(workflowJobId))
                return Guid.Empty;

            QueryExpression query = new QueryExpression("bookableresourcebooking")
            {
                ColumnSet = new ColumnSet("bookableresourcebookingid"),
                Criteria = new FilterExpression
                {
                    Conditions =
            {
                new ConditionExpression("acl_xoi_workflowjobid", ConditionOperator.Equal, workflowJobId)
            }
                }
            };

            var result = await DataverseApi.Instance.RetrieveMultipleAsync(query);
            return result.Entities.FirstOrDefault()?.Id ?? Guid.Empty;
        }

        // =========================================================
        // GET TECHNICIAN EMAIL FOR A BOOKING (public wrapper)
        // =========================================================
        public static async Task<string> GetTechnicianEmailFromBookingAsync(Guid bookingId)
        {
            return await Task.Run(() => GetTechnicianInfoFromBooking(bookingId).Email);
        }

        // =========================================================
        // GET OWNER EMAIL FROM BOOKING'S XOi VISION JOB URL
        // Reads sisps_xoi_vision_joburl and extracts the owner field from the payload
        // More reliable than XOi assignees which are always job-level
        // =========================================================
        public static string GetOwnerEmailFromJobUrl(Guid bookingId)
        {
            var booking = DataverseApi.Instance.Retrieve(
                "bookableresourcebooking",
                bookingId,
                new ColumnSet("sisps_xoi_vision_joburl")
            );

            string jobUrl = booking.GetAttributeValue<string>("sisps_xoi_vision_joburl");
            if (string.IsNullOrEmpty(jobUrl))
                return null;

            const string payloadKey = "?payload=";
            int payloadIndex = jobUrl.IndexOf(payloadKey, StringComparison.OrdinalIgnoreCase);
            if (payloadIndex < 0)
                return null;

            string encodedPayload = jobUrl.Substring(payloadIndex + payloadKey.Length);
            string jsonPayload = Uri.UnescapeDataString(encodedPayload);

            // Called for every booking on the job while resolving a webhook. One malformed
            // URL used to throw and fail the webhook for every workflow on the job; treat it
            // as "no owner" so only that booking drops out of the email match.
            try
            {
                var payload = Newtonsoft.Json.Linq.JObject.Parse(jsonPayload);
                return payload["owner"]?.ToString();
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return null;
            }
        }

        // =========================================================
        // RESOLVE BOOKING BY TECHNICIAN EMAIL + CLOSEST SCHEDULED DATE
        // Primary: match assigneeEmail (from getJob(workflowJobId) — per-workflow).
        // Fallback: unmapped-first + closest starttime (if email is missing or no match).
        // =========================================================
        public static async Task<Guid> ResolveBookingByTechnicianAndDateAsync(
            ILogger log,
            List<Guid> bookingIds,
            string assigneeEmail,
            DateTime firedAt)
        {
            log.LogInformation($"ResolveBookingByTechnicianAndDate — start. bookingCount: {bookingIds.Count}, assigneeEmail: '{assigneeEmail}', firedAt: {firedAt}");

            var candidates = new List<(Guid Id, DateTime? Start, string OwnerEmail, string WorkflowId)>();

            foreach (var id in bookingIds)
            {
                var brb = DataverseApi.Instance.Retrieve(
                    "bookableresourcebooking",
                    id,
                    new ColumnSet("starttime", "acl_xoi_workflowjobid")
                );

                var start = brb.Contains("starttime")
                    ? brb.GetAttributeValue<DateTime>("starttime")
                    : (DateTime?)null;

                var wfId = brb.GetAttributeValue<string>("acl_xoi_workflowjobid");
                string ownerEmail = GetOwnerEmailFromJobUrl(id);

                log.LogInformation($"  Candidate booking {id} — ownerEmail: '{ownerEmail}', starttime: {start?.ToString("o") ?? "null"}, workflowJobId: '{wfId ?? "none"}'");

                candidates.Add((id, start, ownerEmail, wfId));
            }

            // Split all candidates into unmapped (open) and mapped (already received a workflow)
            var unmappedCandidates = candidates.Where(c => string.IsNullOrWhiteSpace(c.WorkflowId)).ToList();
            var allMapped = !unmappedCandidates.Any();

            log.LogInformation($"Candidates — total: {candidates.Count}, unmapped (open): {unmappedCandidates.Count}, mapped: {candidates.Count - unmappedCandidates.Count}");

            // 1. Primary: email match against UNMAPPED bookings only
            //    Ensures a completed booking (same technician) is never picked over an open one.
            //    e.g. Booking1(ResourceA, mapped) + Booking3(ResourceA, open) → picks Booking3
            if (!string.IsNullOrEmpty(assigneeEmail) && unmappedCandidates.Any())
            {
                log.LogInformation($"Strategy: email match against {unmappedCandidates.Count} unmapped booking(s) for ownerEmail = '{assigneeEmail}'");

                var emailMatches = unmappedCandidates
                    .Where(c => string.Equals(c.OwnerEmail, assigneeEmail, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                log.LogInformation($"Email match result (unmapped only): {emailMatches.Count} match(es) found");

                if (emailMatches.Count == 1)
                {
                    log.LogInformation($"ResolveBookingByTechnicianAndDate → EXACT EMAIL MATCH (unmapped) → booking {emailMatches[0].Id} (start: {emailMatches[0].Start?.ToString("o") ?? "null"})");
                    return emailMatches[0].Id;
                }

                if (emailMatches.Count > 1)
                {
                    var selected = emailMatches
                        .OrderBy(c => c.Start.HasValue
                            ? Math.Abs((c.Start.Value - firedAt).TotalMinutes)
                            : double.MaxValue)
                        .First();

                    log.LogInformation($"ResolveBookingByTechnicianAndDate → EMAIL MATCH (multiple unmapped, picked closest) → booking {selected.Id} (start: {selected.Start?.ToString("o") ?? "null"})");
                    return selected.Id;
                }

                log.LogWarning($"ResolveBookingByTechnicianAndDate → NO EMAIL MATCH among unmapped bookings for '{assigneeEmail}' — trying all candidates (incl. mapped)");
            }
            else if (string.IsNullOrEmpty(assigneeEmail))
            {
                log.LogWarning("ResolveBookingByTechnicianAndDate — assigneeEmail is empty, skipping email match, using fallback");
            }

            // 1b. Secondary: email match against ALL candidates (incl. already-mapped bookings).
            //     Handles the case where the same technician submits a second workflow —
            //     their booking is already mapped from the first workflow and was excluded above.
            if (!string.IsNullOrEmpty(assigneeEmail))
            {
                var allEmailMatches = candidates
                    .Where(c => string.Equals(c.OwnerEmail, assigneeEmail, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                log.LogInformation($"Email match result (all candidates incl. mapped): {allEmailMatches.Count} match(es) found");

                if (allEmailMatches.Count == 1)
                {
                    log.LogInformation($"ResolveBookingByTechnicianAndDate → EXACT EMAIL MATCH (all candidates) → booking {allEmailMatches[0].Id} (start: {allEmailMatches[0].Start?.ToString("o") ?? "null"})");
                    return allEmailMatches[0].Id;
                }

                if (allEmailMatches.Count > 1)
                {
                    // Among multiple mapped bookings for the same technician, prefer the most recently
                    // scheduled one — it is the booking they are actively working on.
                    // "Closest to firedAt" is wrong here because an older past booking can beat a
                    // future booking simply due to calendar distance.
                    var selected = allEmailMatches
                        .OrderByDescending(c => c.Start ?? DateTime.MinValue)
                        .First();

                    log.LogInformation($"ResolveBookingByTechnicianAndDate → EMAIL MATCH (multiple all candidates, picked latest starttime) → booking {selected.Id} (start: {selected.Start?.ToString("o") ?? "null"})");
                    return selected.Id;
                }

                log.LogWarning($"ResolveBookingByTechnicianAndDate → NO EMAIL MATCH across all candidates for '{assigneeEmail}' — using starttime fallback");
            }

            // 2. Fallback: prefer unmapped bookings by closest starttime.
            //    If all bookings are already mapped (second workflow scenario), fall back to all candidates.
            var pool = allMapped ? candidates : unmappedCandidates;

            if (allMapped)
                log.LogWarning("All bookings already mapped — second workflow scenario, picking by closest starttime across all");
            else
                log.LogInformation($"Fallback: picking by closest starttime among {pool.Count} unmapped booking(s)");

            var fallbackSelected = pool
                .OrderBy(c =>
                    c.Start.HasValue
                        ? Math.Abs((c.Start.Value - firedAt).TotalMinutes)
                        : double.MaxValue)
                .First();

            log.LogInformation($"ResolveBookingByTechnicianAndDate → FALLBACK (closest starttime) → booking {fallbackSelected.Id} (start: {fallbackSelected.Start?.ToString("o") ?? "null"}, owner: '{fallbackSelected.OwnerEmail}')");
            return fallbackSelected.Id;
        }
        //GG added on 9/24/2026
        // =========================================================
        // SET WORK ORDER XOi JOB OWNER FROM FIRST BOOKING
        // =========================================================
        // The first booking created on a work order decides its XOi job owner: that booking's
        // resource is written to msdyn_workorder.acl_xoijobowner. If the work order already has
        // an owner (set earlier, or nominated manually by a dispatcher) it is left untouched,
        // so later bookings never overwrite it and the update cannot re-trigger itself.
        public static async Task SetWorkOrderOwnerFromFirstBookingAsync(ILogger log, Guid workOrderId)
        {
            const string BOOKING_ENTITY = "bookableresourcebooking";
            const string WORK_ORDER_ENTITY = "msdyn_workorder";
            const string WO_OWNER_FIELD = "acl_xoijobowner";
            const string RESOURCE_FIELD = "resource";

            if (workOrderId == Guid.Empty)
            {
                log.LogWarning("SetWorkOrderOwnerFromFirstBooking — empty work order id, skipping.");
                return;
            }

            // 1. Work order already has an owner? Then do nothing.
            var workOrder = await Task.Run(() =>
                DataverseApi.Instance.Retrieve(
                    WORK_ORDER_ENTITY,
                    workOrderId,
                    new ColumnSet(WO_OWNER_FIELD)
                ));

            if (workOrder.GetAttributeValue<EntityReference>(WO_OWNER_FIELD) != null)
            {
                log.LogInformation($"Work order {workOrderId} already has an XOi job owner — skipped.");
                return;
            }

            // 2. Find the FIRST booking (oldest createdon) on this work order that has a resource.
            QueryExpression query = new QueryExpression(BOOKING_ENTITY)
            {
                ColumnSet = new ColumnSet(RESOURCE_FIELD, "createdon"),
                TopCount = 1,
                Criteria = new FilterExpression
                {
                    Conditions =
            {
                new ConditionExpression("msdyn_workorder", ConditionOperator.Equal, workOrderId),
                new ConditionExpression(RESOURCE_FIELD, ConditionOperator.NotNull)
            }
                },
                Orders =
        {
            new OrderExpression("createdon", OrderType.Ascending)
        }
            };

            var response = await DataverseApi.Instance.RetrieveMultipleAsync(query);
            var firstBooking = response.Entities.FirstOrDefault();

            if (firstBooking == null)
            {
                log.LogInformation($"Work order {workOrderId} has no booking with a resource yet — nothing to set.");
                return;
            }

            var resourceRef = firstBooking.GetAttributeValue<EntityReference>(RESOURCE_FIELD);
            if (resourceRef == null)
                return;

            // 3. Write the booking's resource onto the work order.
            Entity update = new Entity(WORK_ORDER_ENTITY, workOrderId)
            {
                [WO_OWNER_FIELD] = new EntityReference("bookableresource", resourceRef.Id)
            };

            await DataverseApi.Instance.UpdateAsync(update);

            log.LogInformation(
                $"Work order {workOrderId} XOi job owner set to resource {resourceRef.Id} ({resourceRef.Name ?? "unnamed"}) from first booking {firstBooking.Id}.");
        }

    }
}