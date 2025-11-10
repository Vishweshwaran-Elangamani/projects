using Microsoft.AspNetCore.Mvc;

using Microsoft.EntityFrameworkCore;


using Relevantz.EEPZ.Data.DBContexts;
using Relevantz.EEPZ.Common.Entities;
using Relevantz.EEPZ.Common.DTOs.Request;
using Relevantz.EEPZ.Common.DTOs.Response;
using Relevantz.EEPZ.Core.Services.Interfaces;

namespace PerformanceManagement.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class AppraisalProcessController : ControllerBase
    {
        private readonly IAppraisalProcessService _appraisalService;
        private readonly EEPZDbContext _context;
        private readonly ILogger<AppraisalProcessController> _logger;

        public AppraisalProcessController(IAppraisalProcessService appraisalService, EEPZDbContext context,ILogger<AppraisalProcessController> logger)
        {
            _appraisalService = appraisalService;
            _context = context;
            _logger = logger;
        }

        /// <summary>
        /// US0115: HR initiates the performance appraisal process
        /// </summary>
        [HttpPost("initiate")]
        public async Task<IActionResult> InitiateAppraisal([FromBody] InitiateAppraisalRequestDto request)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            try
            {
                // ✅ Verify form exists
                var form = await _context.Assessmentforms.FindAsync(request.FormId);
                if (form == null)
                    return BadRequest("Form not found.");

                // ✅ Verify assignedBy user exists and is HR
                var assigner = await _context.Userauthentications
                    .Include(u => u.Employee)
                    .FirstOrDefaultAsync(u => u.UserId == request.AssignedBy);
                if (assigner == null)
                    return BadRequest("Assigning user not found.");

                var assignerDetails = await _context.Employeedetailsmasters
                    .Include(d => d.Role)
                    .FirstOrDefaultAsync(d => d.EmployeeId == assigner.EmployeeId);

                if (assignerDetails == null || assignerDetails.Role == null ||
                    !string.Equals(assignerDetails.Role.RoleCode, "HR", StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest("Only HR users can initiate appraisals.");
                }

                // ✅ Verify all user IDs exist
                var users = await _context.Userauthentications
                    .Where(u => request.UserIds.Contains(u.UserId))
                    .Select(u => u.UserId)
                    .ToListAsync();

                if (users.Count != request.UserIds.Count)
                    return BadRequest("Some user IDs are invalid.");

                // ✅ Calculate eligible users based on form type
                HashSet<int> eligibleUserIds = new HashSet<int>();

                if (form.Type == "Self")
                {
                    var today = DateTime.UtcNow.Date;
                    var reminderDays = 45;
                    var reminderDate = today.AddDays(reminderDays);
                    var targetMonth = reminderDate.Month;

                    var allEmployees = await _context.Userauthentications
                        .Include(u => u.Employee)
                        .Where(u => u.Status == "Active" && u.Employee.EmploymentStatus == "Active" && u.Employee.IsActive == true)
                        .Select(u => new
                        {
                            u.UserId,
                            JoiningDate = u.Employee.JoiningDate.ToDateTime(TimeOnly.MinValue)
                        })
                        .ToListAsync();

                    eligibleUserIds = allEmployees
                        .Where(e =>
                        {
                            var joiningMonth = e.JoiningDate.Month;
                            var firstAppraisalMonth = joiningMonth <= 4 ? 4 : joiningMonth;
                            var eligibleMonth = (e.JoiningDate.AddYears(1) < today) ? 4 : firstAppraisalMonth;
                            return eligibleMonth == targetMonth || (eligibleMonth == 4 && targetMonth == 4);
                        })
                        .Select(e => e.UserId)
                        .ToHashSet();
                }

                var responses = new List<object>();
                var skippedUsers = new List<object>();
                var deadlineDays = request.DeadlineInDays > 0 ? request.DeadlineInDays : 7;

                foreach (var userId in request.UserIds)
                {
                    var userAuth = await _context.Userauthentications.FirstOrDefaultAsync(u => u.UserId == userId);
                    if (userAuth == null)
                    {
                        skippedUsers.Add(new { UserId = userId, Reason = "User not found" });
                        continue;
                    }

                    var userDetails = await _context.Employeedetailsmasters
                        .Include(d => d.Role)
                        .FirstOrDefaultAsync(d => d.EmployeeId == userAuth.EmployeeId);

                    var userRoleCode = userDetails?.Role?.RoleCode ?? string.Empty;

                    // ✅ CRITICAL: HR users can NEVER receive forms
                    if (string.Equals(userRoleCode, "HR", StringComparison.OrdinalIgnoreCase))
                    {
                        skippedUsers.Add(new { UserId = userId, Reason = "HR cannot receive appraisal forms" });
                        continue;
                    }

                    // ✅ Form-specific validations
                    if (form.Type == "Self")
                    {
                        // Exclude Admin for Self forms
                        if (string.Equals(userRoleCode, "ADMIN", StringComparison.OrdinalIgnoreCase))
                        {
                            skippedUsers.Add(new { UserId = userId, Reason = "Role not eligible for Self form" });
                            continue;
                        }

                        // Check eligibility
                        if (!eligibleUserIds.Contains(userId))
                        {
                            skippedUsers.Add(new { UserId = userId, Reason = "Not Eligible" });
                            continue;
                        }
                    }
                    else if (form.Type == "Manager")
                    {
                        // Only managers can receive Manager forms
                        if (!string.Equals(userRoleCode, "MGR", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(userRoleCode, "MANAGER", StringComparison.OrdinalIgnoreCase))
                        {
                            skippedUsers.Add(new { UserId = userId, Reason = "Role not eligible for Manager form" });
                            continue;
                        }
                    }

                    // ✅ Prevent assigning to self
                    if (userId == request.AssignedBy)
                    {
                        skippedUsers.Add(new { UserId = userId, Reason = "Cannot assign to self" });
                        continue;
                    }

                    // ✅ Check if form already assigned
                    var alreadyAssigned = await _context.Assignments
                        .AnyAsync(a => a.FormId == request.FormId && a.EmployeeId == userId && a.Action == "Send");

                    if (alreadyAssigned)
                    {
                        skippedUsers.Add(new { UserId = userId, Reason = "Already Assigned" });
                        continue;
                    }

                    // ✅ Create new assignment with deadline
                    var assignment = new Assignment
                    {
                        FormId = request.FormId,
                        EmployeeId = userId,
                        AssignedBy = request.AssignedBy,
                        AssignedAt = DateTime.UtcNow,
                        Deadline = DateTime.UtcNow.AddDays(deadlineDays),
                        Action = request.Action
                    };

                    _context.Assignments.Add(assignment);
                    await _context.SaveChangesAsync();

                    // ✅ Create progress tracker
                    var progressTracker = new Formprogresstracker
                    {
                        AssignmentId = assignment.AssignmentId,
                        Initiated = true,
                        SentToEmployee = request.Action == "Send",
                        EmployeeCompleted = false,
                        SentToManager = false,
                        ManagerCompleted = false,
                        SentToDeptHead = false,
                        SentToLeadership = false,
                        LastUpdated = DateTime.UtcNow
                    };

                    _context.Formprogresstrackers.Add(progressTracker);
                    await _context.SaveChangesAsync();

                    responses.Add(new
                    {
                        AssignmentId = assignment.AssignmentId,
                        UserId = userId,
                        Deadline = assignment.Deadline.HasValue
                            ? assignment.Deadline.Value.ToString("yyyy-MM-dd")
                            : string.Empty
                    });
                }

                var message = responses.Count > 0
                    ? $"Assignments created successfully for {responses.Count} user(s)."
                    : "No assignments created. All selected users were skipped.";

                return Ok(new
                {
                    success = true,
                    data = responses,
                    skipped = skippedUsers,
                    message = message
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, $"Internal server error: {ex.Message}");
            }
        }

                [HttpGet("all-managers")]
        public async Task<IActionResult> GetAllManagers()
        {
            try
            {
                var managers = await (
                    from ua in _context.Userauthentications.Include(u => u.Employee)
                    where ua.Status == "Active" && ua.Employee.EmploymentStatus == "Active" && ua.Employee.IsActive == true
                    join up in _context.Userprofiles on ua.EmployeeId equals up.EmployeeId into upj
                    from up in upj.DefaultIfEmpty()
                    join ed in _context.Employeedetailsmasters on ua.EmployeeId equals ed.EmployeeId into edj
                    from ed in edj.DefaultIfEmpty()
                    join r in _context.Roles on ed.RoleId equals r.RoleId into rj
                    from r in rj.DefaultIfEmpty()
                    where r != null && (r.RoleCode == "MGR" || r.RoleCode == "MANAGER") && r.RoleCode != "HR"
                    select new
                    {
                        UserId = ua.UserId,
                        EmployeeId = ua.Employee.EmployeeId,
                        JoiningDate = ua.Employee.JoiningDate.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM-dd"),
                        FirstName = up != null ? up.FirstName : null,
                        LastName = up != null ? up.LastName : null,
                        Role = r.RoleCode
                    }
                ).ToListAsync();

                return Ok(new { success = true, data = managers });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        /// <summary>
        /// Get all appraisal details with L1 and L2 reviews
        /// </summary>
     /// <summary>

/// Get all appraisal details with L1 and L2 reviews - ONLY FOR INITIATED FORMS

/// </summary>

[HttpGet("all-details")]

public async Task<IActionResult> GetAllAppraisalDetails()

{

    var profiles = await _context.Userprofiles.AsNoTracking().ToListAsync();

    var userAuths = await _context.Userauthentications.AsNoTracking().ToListAsync();

    var projects = await _context.Projects.AsNoTracking().ToListAsync();

    var projectEmployees = await _context.Projectemployees.AsNoTracking().ToListAsync();

    // ✅ GET ONLY INITIATED ASSIGNMENTS (Action = "Send")

    var initiatedAssignments = await _context.Assignments

        .Where(a => a.Action == "Send")

        .AsNoTracking()

        .ToListAsync();

    var selfAssessments = await _context.Selfassessments

        .Include(sa => sa.Assessmentdetails)

        .ThenInclude(ad => ad.Competency)

        .AsNoTracking()

        .ToListAsync();

    var reviews = await _context.Assessmentreviews.AsNoTracking().ToListAsync();
 
    var results = new List<object>();
 
    // ✅ ONLY LOOP THROUGH EMPLOYEES WHO RECEIVED FORMS (Action="Send")

    foreach (var assignment in initiatedAssignments)

    {

        var userAuth = userAuths.FirstOrDefault(ua => ua.UserId == assignment.EmployeeId);

        if (userAuth == null) continue;

        var profile = profiles.FirstOrDefault(up => up.EmployeeId == userAuth.EmployeeId);

        if (profile == null) continue;
 
        var pe = projectEmployees.FirstOrDefault(p => p.EmployeeId == userAuth.EmployeeId);

        if (pe == null) continue;
 
        var project = projects.FirstOrDefault(p => p.ProjectId == pe.ProjectId);

        if (project == null) continue;
 
        var selfAssessment = selfAssessments

            .Where(sa => sa.EmployeeId == userAuth.UserId)

            .OrderByDescending(sa => sa.SubmittedAt)

            .FirstOrDefault();
 
        if (selfAssessment == null)

        {

            results.Add(new

            {

                EmployeeId = userAuth.EmployeeId,

                EmployeeName = $"{profile.FirstName} {profile.LastName}",

                ProjectName = project.ProjectName,

                SelfAssessmentSubmittedAt = (DateTime?)null,

                Competencies = new List<object>

                {

                    new

                    {

                        CompetencyName = "N/A",

                        EmployeeRating = (int?)null,

                        EmployeeComments = (string)null,

                        L1ReviewerName = (string)null,

                        L1Rating = (int?)null,

                        L1Comments = (string)null,

                        L2ReviewerName = (string)null,

                        L2Rating = (int?)null,

                        L2Comments = (string)null,

                        Status = "Pending",

                        Action = assignment.Action // ✅ Include action field

                    }

                }

            });

            continue;

        }
 
        var l1Auth = project.L1approverEmployeeId.HasValue

            ? userAuths.FirstOrDefault(ua => ua.EmployeeId == project.L1approverEmployeeId)

            : null;
 
        var l2Auth = project.L2approverEmployeeId.HasValue

            ? userAuths.FirstOrDefault(ua => ua.EmployeeId == project.L2approverEmployeeId)

            : null;
 
        var competencies = selfAssessment.Assessmentdetails.Select(detail =>

        {

            var l1Review = l1Auth != null

                ? reviews.FirstOrDefault(r => r.DetailId == detail.DetailId && r.ReviewerId == l1Auth.UserId)

                : null;
 
            var l2Review = l2Auth != null

                ? reviews.FirstOrDefault(r => r.DetailId == detail.DetailId && r.ReviewerId == l2Auth.UserId)

                : null;
 
            string status;

            if (detail.EmployeeRating == null || string.IsNullOrEmpty(detail.EmployeeComments))

                status = "Pending";

            else if (l1Auth == null && l2Auth == null)

                status = "Pending Review";

            else if ((l1Auth != null && l1Review == null) || (l2Auth != null && l2Review == null))

                status = "Pending Assessment";

            else

                status = "Completed";
 
            return new

            {

                CompetencyName = detail.Competency?.Name ?? "Unknown",

                EmployeeRating = detail.EmployeeRating,

                EmployeeComments = detail.EmployeeComments,

                L1ReviewerName = l1Auth != null

                    ? $"{profiles.FirstOrDefault(p => p.EmployeeId == project.L1approverEmployeeId)?.FirstName} {profiles.FirstOrDefault(p => p.EmployeeId == project.L1approverEmployeeId)?.LastName}"

                    : "No L1",

                L1Rating = l1Review?.Rating,

                L1Comments = l1Review?.Comments,

                L2ReviewerName = l2Auth != null

                    ? $"{profiles.FirstOrDefault(p => p.EmployeeId == project.L2approverEmployeeId)?.FirstName} {profiles.FirstOrDefault(p => p.EmployeeId == project.L2approverEmployeeId)?.LastName}"

                    : null,

                L2Rating = l2Review?.Rating,

                L2Comments = l2Review?.Comments,

                Status = status,

                Action = assignment.Action // ✅ Include action field

            };

        }).ToList();
 
        results.Add(new

        {

            EmployeeId = userAuth.EmployeeId,

            EmployeeName = $"{profile.FirstName} {profile.LastName}",

            ProjectName = project.ProjectName,

            SelfAssessmentSubmittedAt = selfAssessment.SubmittedAt,

            Competencies = competencies

        });

    }
 
    return Ok(new

    {

        success = true,

        total = results.Count,

        data = results

    });

}

 

        /// <summary>
        /// Get department head submitted ratings (only showing approved assessments)
        /// </summary>
       [HttpGet("depthead/submitted-ratings")]

public async Task<IActionResult> GetDeptHeadSubmittedRatings()

{

    var profiles = await _context.Userprofiles.AsNoTracking().ToListAsync();

    var userAuths = await _context.Userauthentications.AsNoTracking().ToListAsync();

    var projects = await _context.Projects.AsNoTracking().ToListAsync();

    var projectEmployees = await _context.Projectemployees.AsNoTracking().ToListAsync();

    var selfAssessments = await _context.Selfassessments

        .Include(sa => sa.Assessmentdetails)

        .ThenInclude(ad => ad.Competency)

        .Where(sa => sa.Status == "Submitted")

        .AsNoTracking()

        .ToListAsync();

    var reviews = await _context.Assessmentreviews.AsNoTracking().ToListAsync();
 
    var results = new List<object>();
 
    foreach (var pe in projectEmployees)

    {

        var profile = profiles.FirstOrDefault(up => up.EmployeeId == pe.EmployeeId);

        if (profile == null) continue;
 
        var userAuth = userAuths.FirstOrDefault(ua => ua.EmployeeId == pe.EmployeeId);

        if (userAuth == null) continue;
 
        var project = projects.FirstOrDefault(p => p.ProjectId == pe.ProjectId);

        if (project == null) continue;
 
        var selfAssessment = selfAssessments

            .Where(sa => sa.EmployeeId == userAuth.UserId)

            .OrderByDescending(sa => sa.SubmittedAt)

            .FirstOrDefault();
 
        if (selfAssessment == null || !selfAssessment.Assessmentdetails.Any())

            continue;
 
        var l1Auth = project.L1approverEmployeeId.HasValue

            ? userAuths.FirstOrDefault(ua => ua.EmployeeId == project.L1approverEmployeeId)

            : null;
 
        var l2Auth = project.L2approverEmployeeId.HasValue

            ? userAuths.FirstOrDefault(ua => ua.EmployeeId == project.L2approverEmployeeId)

            : null;
 
        bool hasL1 = l1Auth != null;

        bool hasL2 = l2Auth != null;
 
        bool allL1Approved = hasL1 && selfAssessment.Assessmentdetails.All(d =>

            reviews.Any(r => r.DetailId == d.DetailId && r.ReviewerId == l1Auth.UserId && r.ReviewStatus == "Approved"));
 
        bool allL2Approved = hasL2 && selfAssessment.Assessmentdetails.All(d =>

            reviews.Any(r => r.DetailId == d.DetailId && r.ReviewerId == l2Auth.UserId && r.ReviewStatus == "Approved"));
 
        bool showRecord =

            (hasL1 && hasL2 && (allL1Approved || allL2Approved)) ||

            (hasL1 && !hasL2 && allL1Approved) ||

            (!hasL1 && hasL2 && allL2Approved) ||

            (!hasL1 && !hasL2);
 
        if (!showRecord)

            continue;
 
        var competencies = selfAssessment.Assessmentdetails.Select(detail =>

        {

            var l1Review = hasL1 ? reviews.FirstOrDefault(r => r.DetailId == detail.DetailId && r.ReviewerId == l1Auth.UserId) : null;

            var l2Review = hasL2 ? reviews.FirstOrDefault(r => r.DetailId == detail.DetailId && r.ReviewerId == l2Auth.UserId) : null;
 
            string status;

            if (detail.EmployeeRating == null || string.IsNullOrEmpty(detail.EmployeeComments))

                status = "Pending";

            else if (!hasL1 && !hasL2)

                status = "Pending Review";

            else if ((hasL1 && l1Review == null) || (hasL2 && l2Review == null))

                status = "Pending Assessment";

            else

                status = "Completed";
 
            return new

            {

                CompetencyName = detail.Competency?.Name ?? "Unknown",

                EmployeeRating = detail.EmployeeRating,

                EmployeeComments = detail.EmployeeComments,

                L1ReviewerName = hasL1

                    ? $"{profiles.FirstOrDefault(p => p.EmployeeId == project.L1approverEmployeeId)?.FirstName} {profiles.FirstOrDefault(p => p.EmployeeId == project.L1approverEmployeeId)?.LastName}"

                    : "No L1",

                L1Rating = l1Review?.Rating,

                L1Comments = l1Review?.Comments,

                L1ReviewStatus = l1Review?.ReviewStatus,

                L2ReviewerName = hasL2

                    ? $"{profiles.FirstOrDefault(p => p.EmployeeId == project.L2approverEmployeeId)?.FirstName} {profiles.FirstOrDefault(p => p.EmployeeId == project.L2approverEmployeeId)?.LastName}"

                    : "No L2",

                L2Rating = l2Review?.Rating,

                L2Comments = l2Review?.Comments,

                L2ReviewStatus = l2Review?.ReviewStatus,

                Status = status

            };

        }).ToList();
 
        // Fetch goals assigned to this employee

        var assignedGoalIds = await _context.GoalAssignments

            .Where(ga => ga.AssignedTo == pe.EmployeeId)

            .Select(ga => ga.GoalId)

            .Distinct()

            .ToListAsync();
 
        var employeeGoals = await _context.Goals

            .Where(g => assignedGoalIds.Contains(g.GoalId))

            .Include(g => g.GoalComments)

            .Include(g => g.Goalprogresslogs)

            .Include(g => g.GoalAssignments)

            .Include(g => g.GoalChecklists)

                .ThenInclude(cl => cl.Goalchecklistprogresses)

            .Include(g => g.GoalAttachments)

            .ToListAsync();
 
        var formattedGoals = employeeGoals.Select(g => new

        {

            g.GoalId,

            g.GoalTitle,

            g.GoalDescription,

            g.Goalstatus,

            GoalComments = g.GoalComments.Select(c => new

            {

                c.Goalcommentid,

                Comment = c.GoalComment1,

                c.CommentedOn

            }),

            GoalProgressLogs = g.Goalprogresslogs.Select(p => new

            {

                p.ProgressId,

                p.ProgressPercent,

                p.UpdatedOn

            }),

            GoalAssignments = g.GoalAssignments.Select(a => new

            {

                a.AssignmentId,

                a.AssignedBy,

                a.AssignedOn

            }),

            GoalChecklists = g.GoalChecklists.Select(cl => new

            {

                cl.ChecklistId,

                cl.ItemTitle,

                cl.ItemDescription,

                Progresses = cl.Goalchecklistprogresses.Select(p => new {

                    p.ChecklistProgressId,

                    p.IsCompleted,

                    p.CompletedOn

                })

            }),

            GoalAttachments = g.GoalAttachments.Select(att => new

            {

                att.Goalattachmentsid,

                att.AttachmentTitle,

                att.Attachments,

                att.AttachedOn

            })

        }).ToList();
 
        results.Add(new

        {

            EmployeeId = pe.EmployeeId,

            EmployeeName = $"{profile.FirstName} {profile.LastName}",

            ProjectName = project.ProjectName,

            Competencies = competencies,

            Goals = formattedGoals

        });

    }
 
    return Ok(new { success = true, data = results });

}



        /// <summary>
        /// Get upcoming eligible employees for Self forms (excludes HR and Admin)
        /// </summary>
        [HttpGet("upcoming-eligible")]

        public async Task<IActionResult> GetUpcomingEligibleEmployees()

        {

            var today = DateTime.UtcNow.Date;

            var reminderDays = 45;

            var reminderDate = today.AddDays(reminderDays);

            var targetMonth = reminderDate.Month;

            var currentYear = today.Year;

            // Get employee IDs who have existing appraisal assignments

            var assignedEmployeeIds = await _context.Assignments

                .Select(a => a.EmployeeId)

                .Distinct()

                .ToListAsync();

            var employeesWithRoles = await (

                from ua in _context.Userauthentications.Include(u => u.Employee)

                where ua.Status == "Active"
        && ua.Employee.EmploymentStatus == "Active"
        && ua.Employee.IsActive == true
        && !assignedEmployeeIds.Contains(ua.Employee.EmployeeId) // Exclude assigned employees

                join up in _context.Userprofiles on ua.EmployeeId equals up.EmployeeId into upj

                from up in upj.DefaultIfEmpty()

                join ed in _context.Employeedetailsmasters on ua.EmployeeId equals ed.EmployeeId into edj

                from ed in edj.DefaultIfEmpty()

                join r in _context.Roles on ed.RoleId equals r.RoleId into rj

                from r in rj.DefaultIfEmpty()

                where r == null || (r.RoleCode != "HR" && r.RoleCode != "ADMIN")

                select new

                {

                    ua.UserId,

                    EmployeeId = ua.Employee.EmployeeId,

                    ua.Employee.JoiningDate,

                    FirstName = up != null ? up.FirstName : null,

                    LastName = up != null ? up.LastName : null,

                    RoleCode = r != null ? r.RoleCode : null

                }

            ).ToListAsync();

            var eligibleEmployees = employeesWithRoles

                .Select(e =>

                {

                    var joiningDateTime = e.JoiningDate.ToDateTime(TimeOnly.MinValue);

                    var joiningMonth = joiningDateTime.Month;

                    var firstAppraisalMonth = joiningMonth <= 4 ? 4 : joiningMonth;

                    var eligibleMonth = (joiningDateTime.AddYears(1) < today) ? 4 : firstAppraisalMonth;

                    return new

                    {

                        e.UserId,

                        e.EmployeeId,

                        JoiningDate = joiningDateTime.ToString("yyyy-MM-dd"),

                        e.FirstName,

                        e.LastName,

                        Role = e.RoleCode,

                        EligibleMonth = new DateTime(currentYear, eligibleMonth, 1).ToString("MMMM"),

                        IsAprilAppraisalGroup = eligibleMonth == 4

                    };

                })

                .Where(x => x.IsAprilAppraisalGroup ? targetMonth == 4 : x.EligibleMonth.Equals(new DateTime(currentYear, targetMonth, 1).ToString("MMMM")))

                .ToList();

            return Ok(new { success = true, data = eligibleEmployees });

        }


        /// <summary>

        /// HR gets all pending manager nominations across all opportunities

        /// GET: /api/AppraisalProcess/hr/manager-nominations

        /// </summary>

       
        /// <summary>
        /// Get appraisals by form ID
        /// </summary>
        [HttpGet("form/{formId}")]
        public async Task<IActionResult> GetAppraisalsByFormId(int formId)
        {
            try
            {
                var assignments = await _context.Assignments
                    .Where(a => a.FormId == formId && a.Action == "Send")
                    .Include(a => a.Form)
                    .Include(a => a.EmployeeDraftProfile)
                    .OrderByDescending(a => a.AssignedAt)
                    .Select(a => new
                    {
                        a.AssignmentId,
                        a.FormId,
                        FormName = a.Form.Name,
                        a.EmployeeId,
                        EmployeeName = a.EmployeeDraftProfile.FirstName + " " + a.EmployeeDraftProfile.LastName,
                        a.Action,
                        a.AssignedAt,
                        Deadline = a.Deadline.HasValue ? a.Deadline.Value.ToString("yyyy-MM-dd") : null
                    })
                    .ToListAsync();

                return Ok(new
                {
                    success = true,
                    message = "Operation successful",
                    data = assignments
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = $"Error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Get draft assignments with form and employee names
        /// </summary>
        [HttpGet("drafts")]
        public async Task<IActionResult> GetDraftAssignments()
        {
            var draftAssignments = await _context.Assignments
                .Where(a => a.Action == "Save as Draft")
                .Include(a => a.Form)
                .Include(a => a.EmployeeDraftProfile)
                .Select(a => new
                {
                    a.AssignmentId,
                    a.FormId,
                    FormName = a.Form.Name,
                    a.EmployeeId,
                    EmployeeName = a.EmployeeDraftProfile.FirstName + " " + a.EmployeeDraftProfile.LastName,
                    a.Action,
                    a.AssignedAt
                })
                .ToListAsync();

            return Ok(new { success = true, data = draftAssignments });
        }

        /// <summary>
        /// Get all assignments for a specific employee with completion status
        /// </summary>
        [HttpGet("employee/{userId}")]
        public async Task<IActionResult> GetAssignmentsByUserId(int userId)
        {
            try
            {
                var assignments = await _context.Assignments
                    .Where(a => a.EmployeeId == userId && a.Action == "Send")
                    .Include(a => a.Form)
                    .ThenInclude(f => f.Competencies)
                    .Include(a => a.EmployeeDraftProfile)
                    .OrderByDescending(a => a.AssignedAt)
                    .ToListAsync();

                var result = new List<object>();

                foreach (var assignment in assignments)
                {
                    var isCompleted = await _context.Selfassessments
                        .AnyAsync(sa =>
                            sa.FormId == assignment.FormId &&
                            sa.EmployeeId == userId &&
                            sa.Status == "Submitted");

                    result.Add(new
                    {
                        assignment.AssignmentId,
                        assignment.FormId,
                        FormName = assignment.Form.Name,
                        FormType = assignment.Form.Type,
                        assignment.EmployeeId,
                        EmployeeName = assignment.EmployeeDraftProfile.FirstName + " " + assignment.EmployeeDraftProfile.LastName,
                        assignment.AssignedAt,
                        Deadline = assignment.Deadline.HasValue ? assignment.Deadline.Value.ToString("yyyy-MM-dd") : null,
                        Competencies = assignment.Form.Competencies.Select(c => new
                        {
                            c.CompetencyId,
                            c.Name,
                            c.Description
                        }).ToList(),
                        isCompleted = isCompleted
                    });
                }

                return Ok(new
                {
                    success = true,
                    data = result,
                    message = $"{result.Count} assignment(s) found."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = $"Error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Get all assignments for HR view (includes both submitted and pending)
        /// </summary>
        [HttpGet("all")]
        public async Task<IActionResult> GetAllAssignments()
        {
            try
            {
                var assignments = await _context.Assignments
                    .Where(a => a.Action == "Send")
                    .Include(a => a.Form)
                    .Include(a => a.EmployeeDraftProfile)
                    .OrderByDescending(a => a.AssignedAt)
                    .ToListAsync();

                var result = new List<object>();

                foreach (var assignment in assignments)
                {
                    var isSubmitted = await _context.Selfassessments
                        .AnyAsync(sa =>
                            sa.FormId == assignment.FormId &&
                            sa.EmployeeId == assignment.EmployeeId &&
                            sa.Status == "Submitted");

                    result.Add(new
                    {
                        assignment.AssignmentId,
                        assignment.FormId,
                        FormName = assignment.Form.Name,
                        FormType = assignment.Form.Type,
                        assignment.EmployeeId,
                        EmployeeName = assignment.EmployeeDraftProfile.FirstName + " " + assignment.EmployeeDraftProfile.LastName,
                        assignment.Action,
                        assignment.AssignedAt,
                        IsSubmitted = isSubmitted
                    });
                }

                return Ok(new
                {
                    success = true,
                    data = result
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new
                {
                    success = false,
                    message = $"Error: {ex.Message}"
                });
            }
        }

        /// <summary>
        /// Update a saved draft or sent assignment
        /// </summary>
        [HttpPut("{assignmentId}")]
        public async Task<IActionResult> UpdateDraft(int assignmentId, [FromBody] UpdateDraftRequestDto request)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            try
            {
                var assignment = await _context.Assignments
                    .FirstOrDefaultAsync(a => a.AssignmentId == assignmentId);

                if (assignment == null)
                    return BadRequest(new { success = false, message = "Assignment not found", data = false });

                assignment.Action = request.Action;
                assignment.AssignedAt = DateTime.UtcNow;

                _context.Assignments.Update(assignment);
                await _context.SaveChangesAsync();

                return Ok(new { success = true, message = "Assignment updated successfully", data = true });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"Error updating assignment: {ex.Message}", data = false });
            }
        }
        /// <summary>
        /// Get all active opportunities
        /// GET: /api/AppraisalProcess/opportunities
        /// </summary>
        // [HttpGet("opportunities")]
        // public async Task<IActionResult> GetAllOpportunities()
        // {
        //     try
        //     {
        //         _logger.LogInformation("[OPPORTUNITIES] Fetching all active opportunities");

        //         var opportunities = await _context.Set<Internalopportunity>()
        //             .Include(o => o.Department)
        //             .Where(o => o.Status == "Active")
        //             .Select(o => new
        //             {
        //                 o.OpportunityId,
        //                 o.OpportunityName,
        //                 DepartmentName = o.Department.DepartmentName,
        //                 o.Description,
        //                 o.Requirements,
        //                 o.EligibilityCriteria,
        //                 o.Deadline,
        //                 o.Status
        //             })
        //             .OrderBy(o => o.OpportunityName)
        //             .ToListAsync();

        //         _logger.LogInformation($"[OPPORTUNITIES] Found {opportunities.Count} active opportunities");

        //         return Ok(new
        //         {
        //             success = true,
        //             data = opportunities,
        //             count = opportunities.Count
        //         });
        //     }
        //     catch (Exception ex)
        //     {
        //         _logger.LogError($"[OPPORTUNITIES] Error: {ex.Message}");
        //         return StatusCode(500, new { success = false, message = $"Error: {ex.Message}" });
        //     }
        // }

        /// <summary>
        /// Submit nomination for employee
        /// POST: /api/AppraisalProcess/nominate
        /// </summary>
        // [HttpPost("nominate")]
        // public async Task<IActionResult> NominateEmployee([FromBody] NominationRequest request)
        // {
        //     try
        //     {
        //         _logger.LogInformation($"[NOMINATION] ========== START NOMINATION ==========");
        //         _logger.LogInformation($"[NOMINATION] Nominee={request.NomineeEmployeeId}, Nominator={request.NominatorEmployeeId}, Opp={request.OpportunityId}");

        //         if (!ModelState.IsValid)
        //         {
        //             var errors = ModelState.Values.SelectMany(v => v.Errors);
        //             _logger.LogError($"[NOMINATION] Model validation failed");
        //             return BadRequest(new { success = false, message = "Invalid request data", errors = errors });
        //         }

        //         if (string.IsNullOrWhiteSpace(request.Justification))
        //         {
        //             _logger.LogError("[NOMINATION] Justification is empty");
        //             return BadRequest(new { success = false, message = "❌ Justification is required." });
        //         }

        //         if (request.Justification.Trim().Length < 10)
        //         {
        //             _logger.LogError($"[NOMINATION] Justification too short: {request.Justification.Trim().Length} chars");
        //             return BadRequest(new { success = false, message = "❌ Justification must be at least 10 characters." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] Justification OK: {request.Justification.Trim().Length} chars");

        //         if (!request.OpportunityId.HasValue || request.OpportunityId <= 0)
        //         {
        //             _logger.LogError($"[NOMINATION] Invalid OpportunityId: {request.OpportunityId}");
        //             return BadRequest(new { success = false, message = "❌ Opportunity ID is required." });
        //         }

        //         var opportunity = await _context.Set<Internalopportunity>()
        //             .FirstOrDefaultAsync(o => o.OpportunityId == request.OpportunityId && o.Status == "Active");

        //         if (opportunity == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Opportunity not found: {request.OpportunityId}");
        //             return BadRequest(new { success = false, message = "❌ Opportunity not found." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] Opportunity found: {opportunity.OpportunityName}");

        //         var nominee = await _context.Employees
        //             .FirstOrDefaultAsync(e => e.EmployeeId == request.NomineeEmployeeId);

        //         if (nominee == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Nominee not found: {request.NomineeEmployeeId}");
        //             return BadRequest(new { success = false, message = $"❌ Employee ID {request.NomineeEmployeeId} not found." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] Nominee found: {nominee.EmployeeCompanyId}");

        //         var nominator = await _context.Employees
        //             .FirstOrDefaultAsync(e => e.EmployeeId == request.NominatorEmployeeId);

        //         if (nominator == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Nominator not found: {request.NominatorEmployeeId}");
        //             return BadRequest(new { success = false, message = "❌ Manager not found." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] Nominator found: {nominator.EmployeeCompanyId}");

        //         var nominatorDetails = await _context.Employeedetailsmasters
        //             .Include(d => d.Role)
        //             .FirstOrDefaultAsync(d => d.EmployeeId == request.NominatorEmployeeId);

        //         if (nominatorDetails == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Nominator details not found");
        //             return BadRequest(new { success = false, message = "❌ Manager details not found." });
        //         }

        //         if (nominatorDetails.Role == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Nominator role not found");
        //             return BadRequest(new { success = false, message = "❌ Manager role not found." });
        //         }

        //         if (nominatorDetails.Role.RoleCode != "MGR" && nominatorDetails.Role.RoleCode != "MANAGER")
        //         {
        //             _logger.LogError($"[NOMINATION] Not a manager: {nominatorDetails.Role.RoleCode}");
        //             return BadRequest(new { success = false, message = "❌ Only managers can nominate." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] Nominator verified as manager");

        //         var recentNomination = await _context.Nominations
        //             .Where(n => n.NomineeUserId == request.NomineeEmployeeId
        //                     && n.NominatedByUserId == request.NominatorEmployeeId
        //                     && n.SubmittedAt >= DateTime.UtcNow.AddDays(-30))
        //             .FirstOrDefaultAsync();

        //         if (recentNomination != null)
        //         {
        //             _logger.LogError($"[NOMINATION] Duplicate nomination within 30 days");
        //             return BadRequest(new { success = false, message = "❌ Employee already nominated within 30 days." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] No recent duplicates found");

        //         _logger.LogInformation($"[NOMINATION] Creating nomination...");

        //         var nomination = new Relevantz.EEPZ.Common.Entities.Nomination
        //         {
        //             OpportunityId = request.OpportunityId.Value,
        //             NomineeUserId = request.NomineeEmployeeId,
        //             NominatedByUserId = request.NominatorEmployeeId,
        //             Justification = request.Justification?.Trim(),
        //             NominationType = "ManagerNomination",
        //             Status = "Pending",
        //             SubmittedAt = DateTime.UtcNow
        //         };

        //         _context.Nominations.Add(nomination);
        //         await _context.SaveChangesAsync();

        //         _logger.LogInformation($"[NOMINATION] Created: NominationId={nomination.NominationId}");

        //         var saved = await _context.Nominations
        //             .FirstOrDefaultAsync(n => n.NominationId == nomination.NominationId);

        //         if (saved == null)
        //         {
        //             _logger.LogError($"[NOMINATION] Verification failed!");
        //             return StatusCode(500, new { success = false, message = "❌ Failed to save nomination." });
        //         }

        //         _logger.LogInformation($"[NOMINATION] ✅ SUCCESS");

        //         return Ok(new
        //         {
        //             success = true,
        //             message = "✅ Nomination submitted successfully!",
        //             nominationId = nomination.NominationId,
        //             data = new
        //             {
        //                 nominationId = nomination.NominationId,
        //                 nomineeEmployeeId = nomination.NomineeUserId,
        //                 nominatorEmployeeId = nomination.NominatedByUserId,
        //                 nomineeCompanyId = nominee.EmployeeCompanyId,
        //                 nominatorCompanyId = nominator.EmployeeCompanyId,
        //                 opportunityId = nomination.OpportunityId,
        //                 opportunityName = opportunity.OpportunityName,
        //                 nominationType = nomination.NominationType,
        //                 status = nomination.Status,
        //                 submittedAt = nomination.SubmittedAt.ToString("yyyy-MM-dd HH:mm:ss")
        //             }
        //         });
        //     }
        //     catch (DbUpdateException dbEx)
        //     {
        //         _logger.LogError($"[NOMINATION] DB Error: {dbEx.InnerException?.Message}");
        //         return StatusCode(500, new { success = false, message = $"❌ Database error: {dbEx.InnerException?.Message}" });
        //     }
        //     catch (Exception ex)
        //     {
        //         _logger.LogError($"[NOMINATION] Error: {ex.Message}\n{ex.StackTrace}");
        //         return StatusCode(500, new { success = false, message = $"❌ Error: {ex.Message}" });
        //     }
        // }
        /// <summary>
        /// Get manager's project teams
        /// GET: /api/AppraisalProcess/manager/{managerId}/project-team
        /// </summary>
        [HttpGet("manager/{managerId}/project-team")]
        public async Task<IActionResult> GetManagerProjectTeam(int managerId)
        {
            try
            {
                _logger.LogInformation($"[TEAM] Fetching for manager: {managerId}");

                var projects = await _context.Projects
                    .Where(p => p.L1approverEmployeeId == managerId || p.L2approverEmployeeId == managerId)
                    .ToListAsync();

                if (!projects.Any())
                {
                    return Ok(new { success = true, data = new List<object>(), message = "No projects found." });
                }

                var projectIds = projects.Select(p => p.ProjectId).ToList();
                var projectEmployees = await _context.Projectemployees
                    .Where(pe => projectIds.Contains(pe.ProjectId))
                    .ToListAsync();

                if (!projectEmployees.Any())
                {
                    return Ok(new
                    {
                        success = true,
                        data = projects.Select(p => new
                        {
                            ProjectId = p.ProjectId,
                            ProjectName = p.ProjectName,
                            TeamMembers = new List<object>()
                        }).ToList()
                    });
                }

                var employeeIds = projectEmployees.Select(pe => pe.EmployeeId).Distinct().ToList();

                var employeeDetailsMap = await _context.Employeedetailsmasters
                    .Include(edm => edm.Employee)
                    .Where(edm => employeeIds.Contains(edm.EmployeeId))
                    .ToDictionaryAsync(edm => edm.EmployeeId, edm => edm);

                var allRoles = await _context.Roles.ToDictionaryAsync(r => r.RoleId, r => r);
                var allDepartments = await _context.Departments.ToDictionaryAsync(d => d.DepartmentId, d => d);
                var profiles = await _context.Userprofiles
                    .Where(up => employeeIds.Contains(up.EmployeeId))
                    .ToDictionaryAsync(up => up.EmployeeId, up => up);
                var recognitionRewards = await _context.Recognitionrewards
                    .OrderByDescending(r => r.RewardDate)
                    .ToListAsync();

                var result = projects.Select(p => new
                {
                    ProjectId = p.ProjectId,
                    ProjectName = p.ProjectName,
                    TeamMembers = projectEmployees
                        .Where(pe => pe.ProjectId == p.ProjectId)
                        .Select(pe =>
                        {
                            if (!employeeDetailsMap.ContainsKey(pe.EmployeeId))
                                return null;

                            var edm = employeeDetailsMap[pe.EmployeeId];
                            var profile = profiles.ContainsKey(edm.EmployeeId) ? profiles[edm.EmployeeId] : null;
                            var role = allRoles.ContainsKey(edm.RoleId) ? allRoles[edm.RoleId].RoleName : "Unknown";
                            var department = allDepartments.ContainsKey(edm.DepartmentId) ? allDepartments[edm.DepartmentId].DepartmentName : "Unknown";

                            var latestReward = recognitionRewards
                                .Where(r => r.EmployeeId == pe.EmployeeId)
                                .OrderByDescending(r => r.RewardDate)
                                .FirstOrDefault();

                            return new
                            {
                                employeeId = pe.EmployeeId,
                                userId = pe.EmployeeId,
                                firstName = profile?.FirstName ?? "Unknown",
                                lastName = profile?.LastName ?? "Unknown",
                                designation = $"{role} - {department}",
                                recognition = latestReward?.Reason ?? "No nomination yet"
                            };
                        })
                        .Where(x => x != null)
                        .OrderBy(x => x.firstName)
                        .ToList()
                }).ToList();

                _logger.LogInformation($"[TEAM] Retrieved {result.Count} projects");
                return Ok(new { success = true, data = result });
            }
            catch (Exception ex)
            {
                _logger.LogError($"[TEAM] Error: {ex.Message}");
                return StatusCode(500, new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        // /// <summary>
        // /// Get opportunities nominated for specific employee by manager in last 30 days
        // /// GET: /api/AppraisalProcess/manager/{managerId}/employee/{employeeId}/nominated-opportunities
        // /// </summary>
        // [HttpGet("manager/{managerId}/employee/{employeeId}/nominated-opportunities")]
        // public async Task<IActionResult> GetNominatedOpportunitiesByEmployee(int managerId, int employeeId)
        // {
        //     try
        //     {
        //         _logger.LogInformation($"[NOMINATED_OPPS] Fetching for manager {managerId}, employee {employeeId}");

        //         var nominatedOppIds = await _context.Nominations
        //             .Where(n => n.NominatedByUserId == managerId
        //                 && n.NomineeUserId == employeeId
        //                 && n.SubmittedAt >= DateTime.UtcNow.AddDays(-30))
        //             .Select(n => n.OpportunityId)
        //             .Distinct()
        //             .ToListAsync();

        //         _logger.LogInformation($"[NOMINATED_OPPS] Found {nominatedOppIds.Count} opportunities");

        //         return Ok(new
        //         {
        //             success = true,
        //             nominatedOpportunityIds = nominatedOppIds,
        //             message = $"{nominatedOppIds.Count} opportunities already nominated"
        //         });
        //     }
        //     catch (Exception ex)
        //     {
        //         _logger.LogError($"[NOMINATED_OPPS] Error: {ex.Message}");
        //         return StatusCode(500, new { success = false, message = $"Error: {ex.Message}" });
        //     }
        // }


        /// <summary>
        /// Get user role by userId
        /// </summary>
        [HttpGet("user/{userId}/role")]
        public async Task<IActionResult> GetUserRole(int userId)
        {
            try
            {
                var userAuth = await _context.Userauthentications
                    .FirstOrDefaultAsync(u => u.UserId == userId);

                if (userAuth == null)
                    return NotFound(new { success = false, message = "User not found" });

                var userDetails = await _context.Employeedetailsmasters
                    .Include(d => d.Role)
                    .FirstOrDefaultAsync(d => d.EmployeeId == userAuth.EmployeeId);

                var roleCode = userDetails?.Role?.RoleCode ?? "UNKNOWN";

                return Ok(new
                {
                    success = true,
                    data = new
                    {
                        userId = userId,
                        roleCode = roleCode,
                        isManager = roleCode == "MGR" || roleCode == "MANAGER"
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        

        /// <summary>
        /// Get appraisal by assignment ID
        /// </summary>
        [HttpGet("{assignmentId}")]
        public async Task<IActionResult> GetAppraisalById(int assignmentId)
        {
            var result = await _appraisalService.GetAppraisalByIdAsync(assignmentId);
            if (result.Success)
                return Ok(result);
            return NotFound(result);
        }

    }
}

    /// <summary>
    /// Nomination request model
    /// </summary>
    public class NominationRequest
    {
        [System.ComponentModel.DataAnnotations.Required]
        public int NomineeEmployeeId { get; set; }

    [System.ComponentModel.DataAnnotations.Required]


    public int NominatorEmployeeId { get; set; }

        [System.ComponentModel.DataAnnotations.Required]
        public int? OpportunityId { get; set; }

        [System.ComponentModel.DataAnnotations.Required]
        [System.ComponentModel.DataAnnotations.StringLength(65535, MinimumLength = 10)]
        public string? Justification { get; set; }

        public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
    }





    

