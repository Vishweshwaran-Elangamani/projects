using System.Collections.Generic;
using System.Data;
using Dapper;
using System.Linq;
using System.Threading.Tasks;
using Relevantz.EEPZ.Data.DBContexts;              // ApplicationDbContext
using Relevantz.EEPZ.Common.DTOs.Request;
using Relevantz.EEPZ.Data.Repository.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Relevantz.EEPZ.Data.Repository.Implementations;
public partial class ManagerReviewRepository : IManagerReviewRepository
{
    private readonly EEPZDbContext _ctx;
    public ManagerReviewRepository(EEPZDbContext ctx) => _ctx = ctx;

    // =========================================================
    // L1 (Approver) — submitted forms list
    // =========================================================
    public async Task<IEnumerable<ApproverAssignmentRowDto>> GetApproverSubmittedFormsAsync(
        int approverUserId, int page, int pageSize)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 25;
        var offset = (page - 1) * pageSize;

        const string sql = @"
WITH l1 AS (
  SELECT edm.EmployeeMasterId AS L1EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @approverUserId
),
scope_assessments AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l1                            ON p.L1ApproverEmployeeId = l1.L1EdmId
  WHERE sa.status = 'Submitted'
),
-- NEW: detect if any L1 (Approver) review exists for an assessment
latest_l1 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Approver' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
has_any_l1 AS (
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN latest_l1 t ON t.detail_id = ad.detail_id
  GROUP BY ad.assessment_id
),
-- existing: detect L2 decisions (Approved/Rejected)
latest_l2 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Reviewer' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
l2_status AS (
  SELECT ar.detail_id, ar.review_status
  FROM AssessmentReview ar
  JOIN latest_l2 t ON t.max_id = ar.review_id
),
decided_assessments AS (
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN l2_status s ON s.detail_id = ad.detail_id
  WHERE s.review_status IN ('Approved','Rejected')
  GROUP BY ad.assessment_id
)
SELECT 
  sa.assessment_id        AS AssessmentId,
  COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, emp.EmployeeCompanyId) AS EmployeeName,
  f.name                  AS FormName,
  sa.submitted_at         AS SubmittedAt,
  sa.status               AS Status,
  GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
FROM scope_assessments s
JOIN SelfAssessment sa             ON sa.assessment_id = s.assessment_id
LEFT JOIN decided_assessments da   ON da.assessment_id = sa.assessment_id
LEFT JOIN has_any_l1 h1            ON h1.assessment_id = sa.assessment_id     -- NEW
JOIN AssessmentForm f              ON f.form_id = sa.form_id
JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
LEFT JOIN UserProfile up           ON up.EmployeeId = emp.EmployeeId
JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
JOIN Project p                     ON p.ProjectId = pe.ProjectId
WHERE da.assessment_id IS NULL      -- hide if L2 has decided
  AND h1.assessment_id IS NULL      -- NEW: hide if L1 already reviewed
GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt, Status
ORDER BY sa.submitted_at DESC
LIMIT @pageSize OFFSET @offset;";

        var conn = _ctx.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync();

        return await conn.QueryAsync<ApproverAssignmentRowDto>(sql, new { approverUserId, pageSize, offset });
    }

    // =========================================================
    // L2 (Reviewer) — submitted forms list with gating
    // =========================================================
    public async Task<IEnumerable<ApproverAssignmentRowDto>> GetReviewerSubmittedFormsAsync(
        int reviewerUserId, int page, int pageSize)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 25;
        var offset = (page - 1) * pageSize;

        const string sql = @"
WITH l2 AS (
  SELECT edm.EmployeeMasterId AS L2EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @reviewerUserId
),
scope_assessments AS (
  SELECT DISTINCT sa.assessment_id, p.L1ApproverEmployeeId
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l2                            ON p.L2ApproverEmployeeId = l2.L2EdmId
  WHERE sa.status = 'Submitted'
),
latest_l1 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Approver' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
has_any_l1 AS (
  -- assessments that have at least one L1 review (for projects that have L1)
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN latest_l1 t ON t.detail_id = ad.detail_id
  GROUP BY ad.assessment_id
),
latest_l2 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Reviewer' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
l2_status AS (
  SELECT ar.detail_id, ar.review_status
  FROM AssessmentReview ar
  JOIN latest_l2 t ON t.max_id = ar.review_id
),
decided_assessments AS (
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN l2_status s ON s.detail_id = ad.detail_id
  WHERE s.review_status IN ('Approved','Rejected')
  GROUP BY ad.assessment_id
),
visible AS (
  SELECT sa.assessment_id
  FROM scope_assessments sa
  LEFT JOIN decided_assessments da ON da.assessment_id = sa.assessment_id
  WHERE da.assessment_id IS NULL
    AND (
      sa.L1ApproverEmployeeId IS NULL      -- L2-only projects → always visible
      OR sa.assessment_id IN (SELECT assessment_id FROM has_any_l1)  -- L1+L2 → show only after L1 reviewed something
    )
)
SELECT 
  sa.assessment_id        AS AssessmentId,
  COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, emp.EmployeeCompanyId) AS EmployeeName,
  f.name                  AS FormName,
  sa.submitted_at         AS SubmittedAt,
  sa.status               AS Status,
  GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
FROM visible v
JOIN SelfAssessment sa             ON sa.assessment_id = v.assessment_id
JOIN AssessmentForm f              ON f.form_id = sa.form_id
JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
LEFT JOIN UserProfile up           ON up.EmployeeId = emp.EmployeeId
JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
JOIN Project p                     ON p.ProjectId = pe.ProjectId
GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt, Status
ORDER BY sa.submitted_at DESC
LIMIT @pageSize OFFSET @offset;";

        var conn = _ctx.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync();

        return await conn.QueryAsync<ApproverAssignmentRowDto>(sql, new { reviewerUserId, pageSize, offset });
    }

  // =========================================================
  // L1 (Approver) — submit ratings & comments
  // Inserts one row per detail into AssessmentReview
  // =========================================================
  public async Task<int> SaveApproverReviewAsync(int approverUserId, SubmitReviewDto dto)
  {
    if (dto is null || dto.Items is null || dto.Items.Count == 0)
      return 0;

    const string validateSql = @"
WITH l1 AS (
  SELECT edm.EmployeeMasterId AS L1EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @approverUserId
),
scope_assessment AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l1                            ON p.L1ApproverEmployeeId = l1.L1EdmId
  WHERE sa.assessment_id = @assessmentId
    AND sa.status = 'Submitted'
),
valid_details AS (
  SELECT ad.detail_id
  FROM AssessmentDetail ad
  JOIN scope_assessment s ON s.assessment_id = ad.assessment_id
)
SELECT 
  (SELECT COUNT(*) FROM scope_assessment)  AS IsAssessmentInScope,
  (SELECT COUNT(*) FROM valid_details)     AS ValidDetailCount;
";

    const string insertSql = @"
INSERT INTO AssessmentReview
  (detail_id, reviewer_id, reviewer_role, rating, comments, reviewed_at, review_status)
VALUES
  (@detailId, @approverUserId, 'Approver', @rating, @comments, NOW(), 'Pending');
";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    using var tx = await conn.BeginTransactionAsync();

    // Validate scope
    var validate = await conn.QuerySingleAsync<(int IsAssessmentInScope, int ValidDetailCount)>(
        validateSql, new { approverUserId, assessmentId = dto.AssessmentId }, tx);

    if (validate.IsAssessmentInScope <= 0)
    {
      await tx.RollbackAsync();
      return 0; // Assessment not under this L1
    }

    // Ensure all posted details belong to this assessment
    var postedIds = dto.Items.Select(i => i.DetailId).Distinct().ToArray();
    if (postedIds.Length == 0)
    {
      await tx.RollbackAsync();
      return 0;
    }

    var validCount = await conn.ExecuteScalarAsync<int>(
        @"SELECT COUNT(*) FROM AssessmentDetail WHERE assessment_id=@aid AND detail_id IN @ids;",
        new { aid = dto.AssessmentId, ids = postedIds }, tx);

    if (validCount != postedIds.Length)
    {
      await tx.RollbackAsync();
      return 0;
    }

    // Insert rows
    // Insert rows
var affected = 0;
foreach (var item in dto.Items)
{
    affected += await conn.ExecuteAsync(
        insertSql,
        new
        {
            detailId = item.DetailId,
            approverUserId,
            rating = item.Rating,
            comments = item.Comments
        },
        tx);
}

// ✅ auto-reset L2 decision while we're still inside the same transaction
await conn.ExecuteAsync(@"
UPDATE AssessmentReview ar
JOIN AssessmentDetail ad ON ad.detail_id = ar.detail_id
SET ar.review_status = 'Pending'
WHERE ad.assessment_id = @assessmentId
  AND ar.reviewer_role = 'Reviewer'
  AND ar.review_status = 'Rejected';",
  new { assessmentId = dto.AssessmentId }, tx);

// Commit after all writes
await tx.CommitAsync();

// return after commit
return affected;
  }
    // ========== L2 READ: full assessment view with employee + L1 + L2 latest ==========
public async Task<ReviewerAssessmentViewDto?> GetAssessmentForReviewerAsync(int reviewerUserId, int assessmentId)
{
    const string sql = @"
WITH l2 AS (
  SELECT edm.EmployeeMasterId AS L2EdmId
  FROM UserAuthentication ua
  JOIN Employee e ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @reviewerUserId
),
scope AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l2                            ON p.L2ApproverEmployeeId = l2.L2EdmId
  WHERE sa.assessment_id = @assessmentId
    AND sa.status = 'Submitted'
    AND (
         p.L1ApproverEmployeeId IS NULL
         OR EXISTS (
             SELECT 1
             FROM AssessmentReview ar
             JOIN AssessmentDetail ad2 ON ad2.detail_id = ar.detail_id
             WHERE ar.reviewer_role = 'Approver' AND ar.detail_id IS NOT NULL
               AND ad2.assessment_id = sa.assessment_id
         )
    )
),
latest_l1 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Approver'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
latest_l2 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Reviewer'
      AND detail_id IS NOT NULL
      AND rating >= 0           -- ignore decision-note rows
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
header AS (
  SELECT
    sa.assessment_id AS AssessmentId,
    COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, e.EmployeeCompanyId) AS EmployeeName,
    f.name AS FormName,
    sa.submitted_at AS SubmittedAt,
    GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
  FROM SelfAssessment sa
  JOIN scope s ON s.assessment_id = sa.assessment_id
  JOIN AssessmentForm f ON f.form_id = sa.form_id
  JOIN UserAuthentication emp_ua ON emp_ua.UserId = sa.employee_id
  JOIN Employee e ON e.EmployeeId = emp_ua.EmployeeId
  LEFT JOIN UserProfile up ON up.EmployeeId = e.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = e.EmployeeId
  JOIN ProjectEmployees pe ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p ON p.ProjectId = pe.ProjectId
  GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt
)
SELECT 
  h.AssessmentId,
  h.EmployeeName,
  h.FormName,
  h.SubmittedAt,
  h.Project,
  ad.detail_id       AS DetailId,
  c.name             AS CompetencyName,
  ad.employee_rating AS EmployeeRating,
  ad.employee_comments AS EmployeeComments,
  l1.rating          AS ApproverRating,
  l1.comments        AS ApproverComments,
  l2.rating          AS ReviewerRating,
  l2.comments        AS ReviewerComments
FROM header h
JOIN AssessmentDetail ad ON ad.assessment_id = h.AssessmentId
JOIN Competency c ON c.competency_id = ad.competency_id
LEFT JOIN latest_l1 l1 ON l1.detail_id = ad.detail_id
LEFT JOIN latest_l2 l2 ON l2.detail_id = ad.detail_id
ORDER BY c.display_order IS NULL, c.display_order, c.name;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    var rows = (await conn.QueryAsync(sql, new { reviewerUserId, assessmentId }))
        .ToList();

    if (!rows.Any()) return null;

    // build DTO
    var head = rows[0];
    var items = rows.Select(r => new CompetencyReviewRowDto(
        DetailId:        (int)r.DetailId,
        CompetencyName:  (string)r.CompetencyName,
        EmployeeRating:  (int?)r.EmployeeRating,
        EmployeeComments:(string?)r.EmployeeComments,
        ApproverRating:  (int?)r.ApproverRating,
        ApproverComments:(string?)r.ApproverComments,
        ReviewerRating:  (int?)r.ReviewerRating,
        ReviewerComments:(string?)r.ReviewerComments
    )).ToList();

    return new ReviewerAssessmentViewDto(
        AssessmentId: (int)head.AssessmentId,
        EmployeeName: (string)head.EmployeeName,
        FormName:     (string)head.FormName,
        SubmittedAt:  (DateTime)head.SubmittedAt,
        Project:      (string)head.Project,
        Items:        items
    );
}

// ========== L2 SAVE per-competency ratings/comments ==========
public async Task<int> SaveReviewerReviewAsync(int reviewerUserId, SubmitReviewDto dto)
{
    if (dto is null || dto.Items is null || dto.Items.Count == 0) return 0;

    const string scopeSql = @"
WITH l2 AS (
  SELECT edm.EmployeeMasterId AS L2EdmId
  FROM UserAuthentication ua
  JOIN Employee e ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @reviewerUserId
),
scope AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l2                            ON p.L2ApproverEmployeeId = l2.L2EdmId
  WHERE sa.assessment_id = @assessmentId
    AND sa.status = 'Submitted'
    AND (
         p.L1ApproverEmployeeId IS NULL
         OR EXISTS (
             SELECT 1
             FROM AssessmentReview ar
             JOIN AssessmentDetail ad2 ON ad2.detail_id = ar.detail_id
             WHERE ar.reviewer_role = 'Approver' AND ar.detail_id IS NOT NULL
               AND ad2.assessment_id = sa.assessment_id
         )
    )
)
SELECT COUNT(*) FROM scope;";

    const string validateDetails = @"SELECT COUNT(*) FROM AssessmentDetail WHERE assessment_id=@aid AND detail_id IN @ids;";
    const string insertSql = @"
INSERT INTO AssessmentReview
  (detail_id, reviewer_id, reviewer_role, rating, comments, reviewed_at, review_status)
VALUES
  (@detailId, @reviewerUserId, 'Reviewer', @rating, @comments, NOW(), 'Pending');";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();
    using var tx = await conn.BeginTransactionAsync();

    var inScope = await conn.ExecuteScalarAsync<int>(scopeSql,
        new { reviewerUserId, assessmentId = dto.AssessmentId }, tx);
    if (inScope <= 0) { await tx.RollbackAsync(); return 0; }

    var ids = dto.Items.Select(x => x.DetailId).Distinct().ToArray();
    var valid = await conn.ExecuteScalarAsync<int>(validateDetails,
        new { aid = dto.AssessmentId, ids }, tx);
    if (valid != ids.Length) { await tx.RollbackAsync(); return 0; }

    var saved = 0;
    foreach (var it in dto.Items)
    {
        saved += await conn.ExecuteAsync(insertSql, new {
            detailId = it.DetailId,
            reviewerUserId,
            rating = it.Rating,
            comments = it.Comments
        }, tx);
    }

    await tx.CommitAsync();
    return saved;
}

  // ========== L2 DECISION: approve / reject ==========
  // ========== L2 DECISION: approve / reject (with APPROVED lock) ==========
// ========== L2 DECISION: approve / reject (with APPROVED lock + no-L1 guard) ==========
public async Task<bool> SetReviewerDecisionAsync(

    int reviewerUserId,

    int assessmentId,

    string decision,

    string? reviewerComment)

{

    decision = (decision ?? "").Trim();

    var approved = string.Equals(decision, "Approved", StringComparison.OrdinalIgnoreCase);

    var rejected = string.Equals(decision, "Rejected", StringComparison.OrdinalIgnoreCase);

    if (!approved && !rejected) return false;
 
    const string scopeSql = @"

WITH l2 AS (

  SELECT edm.EmployeeMasterId AS L2EdmId

  FROM UserAuthentication ua

  JOIN Employee e ON e.EmployeeId = ua.EmployeeId

  JOIN EmployeeDetailsMaster edm ON edm.EmployeeId = e.EmployeeId

  WHERE ua.UserId = @reviewerUserId

)

SELECT COUNT(*)

FROM SelfAssessment sa

JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id

JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId

JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId

JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId

JOIN Project p                     ON p.ProjectId = pe.ProjectId

JOIN l2                            ON p.L2ApproverEmployeeId = l2.L2EdmId

WHERE sa.assessment_id = @assessmentId

  AND sa.status = 'Submitted'

  AND (

       p.L1ApproverEmployeeId IS NULL

       OR EXISTS (

           SELECT 1

           FROM AssessmentReview ar

           JOIN AssessmentDetail ad2 ON ad2.detail_id = ar.detail_id

           WHERE ar.reviewer_role = 'Approver'

             AND ad2.assessment_id = sa.assessment_id

       )

  );";
 
    const string detailsSql = @"SELECT detail_id FROM AssessmentDetail WHERE assessment_id=@aid;";
 
    const string updatePerCompetencySql = @"

UPDATE AssessmentReview

SET review_status = @decision, reviewed_at = NOW()

WHERE reviewer_role = 'Reviewer'

  AND reviewer_id   = @reviewerUserId

  AND detail_id     IN @detailIds;";
 
    const string insertDecisionNoteSql = @"

INSERT INTO AssessmentReview

  (detail_id, reviewer_id, reviewer_role, rating, comments, reviewed_at, review_status)

VALUES

  (@firstDetailId, @reviewerUserId, 'Reviewer', -1, @note, NOW(), @decision);";
 
    var conn = _ctx.Database.GetDbConnection();

    if (conn.State != ConnectionState.Open) await conn.OpenAsync();
 
    var inScope = await conn.ExecuteScalarAsync<int>(scopeSql, new { reviewerUserId, assessmentId });

    if (inScope <= 0) return false;
 
    using var tx = await conn.BeginTransactionAsync();
 
    var detailIds = (await conn.QueryAsync<int>(detailsSql, new { aid = assessmentId }, tx)).ToArray();

    if (detailIds.Length == 0) { await tx.RollbackAsync(); return false; }
 
    var finalDecision = approved ? "Approved" : "Rejected";
 
    await conn.ExecuteAsync(updatePerCompetencySql,

        new { decision = finalDecision, reviewerUserId, detailIds }, tx);
 
    var note = reviewerComment ?? (approved ? "Reviewer Approved" : "Reviewer Rejected");

    await conn.ExecuteAsync(insertDecisionNoteSql,

        new {

            firstDetailId = detailIds[0],

            reviewerUserId,

            note,

            decision = finalDecision

        }, tx);
 
    await tx.CommitAsync();
 
    // ✅ Update FormProgressTracker using EF Core

    try

    {

        var assessment = await _ctx.Selfassessments

            .FirstOrDefaultAsync(a => a.AssessmentId == assessmentId);
 
        if (assessment != null)

        {

            var tracker = await _ctx.Formprogresstrackers

                .Include(t => t.Assignment)

                .FirstOrDefaultAsync(t => t.Assignment.EmployeeId == assessment.EmployeeId 
&& t.Assignment.FormId == assessment.FormId);
 
            if (tracker != null)

            {

                tracker.ManagerCompleted = true;

                tracker.LastUpdated = DateTime.UtcNow;

                await _ctx.SaveChangesAsync();

            }

        }

    }

    catch

    {

        // Log if needed, but don't fail since review decision already committed

    }
 
    return true;

}

 

 
  public async Task<IEnumerable<ApproverAssignmentRowDto>> GetApproverReworkFormsAsync(
      int approverUserId, int page, int pageSize)
  {
    if (page < 1) page = 1;
    if (pageSize < 1) pageSize = 25;
    var offset = (page - 1) * pageSize;

    const string sql = @"
WITH l1 AS (
  SELECT edm.EmployeeMasterId AS L1EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @approverUserId
),
scope_assessments AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l1                            ON p.L1ApproverEmployeeId = l1.L1EdmId
),
latest_l2 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Reviewer' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
l2_status AS (
  SELECT ar.detail_id, ar.review_status
  FROM AssessmentReview ar
  JOIN latest_l2 t ON t.max_id = ar.review_id
)
SELECT 
  sa.assessment_id        AS AssessmentId,
  COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, emp.EmployeeCompanyId) AS EmployeeName,
  f.name                  AS FormName,
  sa.submitted_at         AS SubmittedAt,
  sa.status               AS Status,
  GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
FROM scope_assessments s
JOIN SelfAssessment sa             ON sa.assessment_id = s.assessment_id
JOIN AssessmentDetail ad           ON ad.assessment_id = sa.assessment_id
JOIN l2_status ls                  ON ls.detail_id = ad.detail_id
JOIN AssessmentForm f              ON f.form_id = sa.form_id
JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
LEFT JOIN UserProfile up           ON up.EmployeeId = emp.EmployeeId
JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
JOIN Project p                     ON p.ProjectId = pe.ProjectId
WHERE ls.review_status = 'Rejected'
GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt, Status
ORDER BY sa.submitted_at DESC
LIMIT @pageSize OFFSET @offset;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    return await conn.QueryAsync<ApproverAssignmentRowDto>(
        sql, new { approverUserId, pageSize, offset });
  }
  public async Task<ReviewerAssessmentViewDto?> GetAssessmentForApproverAsync(int approverUserId, int assessmentId)
  {
    const string sql = @"
WITH l1 AS (
  SELECT edm.EmployeeMasterId AS L1EdmId
  FROM UserAuthentication ua
  JOIN Employee e ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @approverUserId
),
scope AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l1                            ON p.L1ApproverEmployeeId = l1.L1EdmId
  WHERE sa.assessment_id = @assessmentId
    AND sa.status = 'Submitted'
),
latest_l1 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Approver'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
latest_l2 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Reviewer'
      AND detail_id IS NOT NULL
      AND rating >= 0           -- ignore decision-note rows
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
header AS (
  SELECT
    sa.assessment_id AS AssessmentId,
    COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, e.EmployeeCompanyId) AS EmployeeName,
    f.name AS FormName,
    sa.submitted_at AS SubmittedAt,
    GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
  FROM SelfAssessment sa
  JOIN scope s ON s.assessment_id = sa.assessment_id
  JOIN AssessmentForm f ON f.form_id = sa.form_id
  JOIN UserAuthentication emp_ua ON emp_ua.UserId = sa.employee_id
  JOIN Employee e ON e.EmployeeId = emp_ua.EmployeeId
  LEFT JOIN UserProfile up ON up.EmployeeId = e.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = e.EmployeeId
  JOIN ProjectEmployees pe ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p ON p.ProjectId = pe.ProjectId
  GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt
)
SELECT 
  h.AssessmentId,
  h.EmployeeName,
  h.FormName,
  h.SubmittedAt,
  h.Project,
  ad.detail_id       AS DetailId,
  c.name             AS CompetencyName,
  ad.employee_rating AS EmployeeRating,
  ad.employee_comments AS EmployeeComments,
  l1.rating          AS ApproverRating,
  l1.comments        AS ApproverComments,
  l2.rating          AS ReviewerRating,
  l2.comments        AS ReviewerComments
FROM header h
JOIN AssessmentDetail ad ON ad.assessment_id = h.AssessmentId
JOIN Competency c ON c.competency_id = ad.competency_id
LEFT JOIN latest_l1 l1 ON l1.detail_id = ad.detail_id
LEFT JOIN latest_l2 l2 ON l2.detail_id = ad.detail_id
ORDER BY c.display_order IS NULL, c.display_order, c.name;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    var rows = (await conn.QueryAsync(sql, new { approverUserId, assessmentId })).ToList();
    if (!rows.Any()) return null;

    var head = rows[0];
    var items = rows.Select(r => new CompetencyReviewRowDto(
        DetailId: (int)r.DetailId,
        CompetencyName: (string)r.CompetencyName,
        EmployeeRating: (int?)r.EmployeeRating,
        EmployeeComments: (string?)r.EmployeeComments,
        ApproverRating: (int?)r.ApproverRating,
        ApproverComments: (string?)r.ApproverComments,
        ReviewerRating: (int?)r.ReviewerRating,
        ReviewerComments: (string?)r.ReviewerComments
    )).ToList();

    return new ReviewerAssessmentViewDto(
        AssessmentId: (int)head.AssessmentId,
        EmployeeName: (string)head.EmployeeName,
        FormName: (string)head.FormName,
        SubmittedAt: (DateTime)head.SubmittedAt,
        Project: (string)head.Project,
        Items: items
    );
  }
  public async Task<IEnumerable<ReviewerAssessmentViewDto>> GetApproverAssessmentsWithDetailsAsync(
      int approverUserId, int page, int pageSize)
  {
    if (page < 1) page = 1;
    if (pageSize < 1) pageSize = 25;
    var offset = (page - 1) * pageSize;

    const string sql = @"
WITH l1 AS (
  SELECT edm.EmployeeMasterId AS L1EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @approverUserId
),
scope_assessments AS (
  SELECT DISTINCT sa.assessment_id
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l1                            ON p.L1ApproverEmployeeId = l1.L1EdmId
  WHERE sa.status = 'Submitted'
),
latest_l1 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Approver'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
latest_l2 AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Reviewer'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
headers AS (
  SELECT 
    sa.assessment_id AS AssessmentId,
    COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, emp.EmployeeCompanyId) AS EmployeeName,
    f.name AS FormName,
    sa.submitted_at AS SubmittedAt,
    GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
  FROM scope_assessments s
  JOIN SelfAssessment sa             ON sa.assessment_id = s.assessment_id
  JOIN AssessmentForm f              ON f.form_id = sa.form_id
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  LEFT JOIN UserProfile up           ON up.EmployeeId = emp.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt
  ORDER BY sa.submitted_at DESC
  LIMIT @pageSize OFFSET @offset
)
SELECT 
  h.AssessmentId,
  h.EmployeeName,
  h.FormName,
  h.SubmittedAt,
  h.Project,
  ad.detail_id        AS DetailId,
  c.name              AS CompetencyName,
  ad.employee_rating  AS EmployeeRating,
  ad.employee_comments AS EmployeeComments,
  l1.rating           AS ApproverRating,
  l1.comments         AS ApproverComments,
  l2.rating           AS ReviewerRating,
  l2.comments         AS ReviewerComments
FROM headers h
JOIN AssessmentDetail ad ON ad.assessment_id = h.AssessmentId
JOIN Competency c        ON c.competency_id = ad.competency_id
LEFT JOIN latest_l1 l1   ON l1.detail_id = ad.detail_id
LEFT JOIN latest_l2 l2   ON l2.detail_id = ad.detail_id
ORDER BY h.SubmittedAt DESC, c.display_order IS NULL, c.display_order, c.name;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    var rows = (await conn.QueryAsync(sql, new { approverUserId, pageSize, offset })).ToList();
    if (rows.Count == 0) return Enumerable.Empty<ReviewerAssessmentViewDto>();

    // group rows -> one DTO per assessment
    var groups = rows.GroupBy(r => (int)r.AssessmentId);
    var result = new List<ReviewerAssessmentViewDto>();
    foreach (var g in groups)
    {
      var head = g.First();
      var items = g.Select(r => new CompetencyReviewRowDto(
          DetailId: (int)r.DetailId,
          CompetencyName: (string)r.CompetencyName,
          EmployeeRating: (int?)r.EmployeeRating,
          EmployeeComments: (string?)r.EmployeeComments,
          ApproverRating: (int?)r.ApproverRating,
          ApproverComments: (string?)r.ApproverComments,
          ReviewerRating: (int?)r.ReviewerRating,
          ReviewerComments: (string?)r.ReviewerComments
      )).ToList();

      result.Add(new ReviewerAssessmentViewDto(
          AssessmentId: (int)head.AssessmentId,
          EmployeeName: (string)head.EmployeeName,
          FormName: (string)head.FormName,
          SubmittedAt: (DateTime)head.SubmittedAt,
          Project: (string)head.Project,
          Items: items
      ));
    }

    return result;
  }
  public async Task<IEnumerable<ReviewerAssessmentViewDto>> GetReviewerAssessmentsWithDetailsAsync(
    int reviewerUserId, int page, int pageSize)
  {
    if (page < 1) page = 1;
    if (pageSize < 1) pageSize = 25;
    var offset = (page - 1) * pageSize;

    const string sql = @"
WITH l2 AS (
  SELECT edm.EmployeeMasterId AS L2EdmId
  FROM UserAuthentication ua
  JOIN Employee e                 ON e.EmployeeId = ua.EmployeeId
  JOIN EmployeeDetailsMaster edm  ON edm.EmployeeId = e.EmployeeId
  WHERE ua.UserId = @reviewerUserId
),
scope_assessments AS (
  SELECT DISTINCT sa.assessment_id, p.L1ApproverEmployeeId
  FROM SelfAssessment sa
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  JOIN l2                            ON p.L2ApproverEmployeeId = l2.L2EdmId
  WHERE sa.status = 'Submitted'
),
-- has any L1 review rows?
latest_l1 AS (
  SELECT ar.detail_id, MAX(ar.review_id) AS max_id
  FROM AssessmentReview ar
  WHERE ar.reviewer_role = 'Approver' AND ar.detail_id IS NOT NULL
  GROUP BY ar.detail_id
),
has_any_l1 AS (
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN latest_l1 t ON t.detail_id = ad.detail_id
  GROUP BY ad.assessment_id
),
-- latest L1 and latest L2 rows to display
latest_l1_rows AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Approver'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
latest_l2_rows AS (
  SELECT ar.*
  FROM AssessmentReview ar
  JOIN (
    SELECT detail_id, MAX(review_id) AS max_id
    FROM AssessmentReview
    WHERE reviewer_role = 'Reviewer'
    GROUP BY detail_id
  ) t ON t.max_id = ar.review_id
),
-- hide if L2 already decided Approved/Rejected
latest_l2_status AS (
  SELECT ar.detail_id, ar.review_status
  FROM latest_l2_rows ar
),
decided AS (
  SELECT ad.assessment_id
  FROM AssessmentDetail ad
  JOIN latest_l2_status s ON s.detail_id = ad.detail_id
  WHERE s.review_status IN ('Approved','Rejected')
  GROUP BY ad.assessment_id
),
-- apply gating: L2-only projects: always visible; L1+L2: only after any L1 exists
visible AS (
  SELECT sa.assessment_id
  FROM scope_assessments sa
  LEFT JOIN decided d ON d.assessment_id = sa.assessment_id
  WHERE d.assessment_id IS NULL
    AND (
      sa.L1ApproverEmployeeId IS NULL
      OR sa.assessment_id IN (SELECT assessment_id FROM has_any_l1)
    )
),
headers AS (
  SELECT
    sa.assessment_id AS AssessmentId,
    COALESCE(NULLIF(CONCAT_WS(' ', up.FirstName, up.LastName), ''), emp_ua.Email, emp.EmployeeCompanyId) AS EmployeeName,
    f.name AS FormName,
    sa.submitted_at AS SubmittedAt,
    GROUP_CONCAT(DISTINCT p.ProjectName ORDER BY p.ProjectName SEPARATOR ', ') AS Project
  FROM visible v
  JOIN SelfAssessment sa             ON sa.assessment_id = v.assessment_id
  JOIN AssessmentForm f              ON f.form_id = sa.form_id
  JOIN UserAuthentication emp_ua     ON emp_ua.UserId = sa.employee_id
  JOIN Employee emp                  ON emp.EmployeeId = emp_ua.EmployeeId
  LEFT JOIN UserProfile up           ON up.EmployeeId = emp.EmployeeId
  JOIN EmployeeDetailsMaster emp_edm ON emp_edm.EmployeeId = emp.EmployeeId
  JOIN ProjectEmployees pe           ON pe.EmployeeId = emp_edm.EmployeeMasterId
  JOIN Project p                     ON p.ProjectId = pe.ProjectId
  GROUP BY sa.assessment_id, EmployeeName, FormName, SubmittedAt
  ORDER BY sa.submitted_at DESC
  LIMIT @pageSize OFFSET @offset
)
SELECT 
  h.AssessmentId,
  h.EmployeeName,
  h.FormName,
  h.SubmittedAt,
  h.Project,
  ad.detail_id         AS DetailId,
  c.name               AS CompetencyName,
  ad.employee_rating   AS EmployeeRating,
  ad.employee_comments AS EmployeeComments,
  l1.rating            AS ApproverRating,
  l1.comments          AS ApproverComments,
  l2.rating            AS ReviewerRating,
  l2.comments          AS ReviewerComments
FROM headers h
JOIN AssessmentDetail ad  ON ad.assessment_id = h.AssessmentId
JOIN Competency c         ON c.competency_id = ad.competency_id
LEFT JOIN latest_l1_rows l1 ON l1.detail_id = ad.detail_id
LEFT JOIN latest_l2_rows l2 ON l2.detail_id = ad.detail_id
ORDER BY h.SubmittedAt DESC, c.display_order IS NULL, c.display_order, c.name;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    var rows = (await conn.QueryAsync(sql, new { reviewerUserId, pageSize, offset })).ToList();
    if (rows.Count == 0) return Enumerable.Empty<ReviewerAssessmentViewDto>();

    // group by assessment -> assemble DTOs
    var grouped = rows.GroupBy(r => (int)r.AssessmentId);
    var list = new List<ReviewerAssessmentViewDto>();
    foreach (var g in grouped)
    {
      var head = g.First();
      var items = g.Select(r => new CompetencyReviewRowDto(
          DetailId: (int)r.DetailId,
          CompetencyName: (string)r.CompetencyName,
          EmployeeRating: (int?)r.EmployeeRating,
          EmployeeComments: (string?)r.EmployeeComments,
          ApproverRating: (int?)r.ApproverRating,
          ApproverComments: (string?)r.ApproverComments,
          ReviewerRating: (int?)r.ReviewerRating,
          ReviewerComments: (string?)r.ReviewerComments
      )).ToList();

      list.Add(new ReviewerAssessmentViewDto(
          AssessmentId: (int)head.AssessmentId,
          EmployeeName: (string)head.EmployeeName,
          FormName: (string)head.FormName,
          SubmittedAt: (DateTime)head.SubmittedAt,
          Project: (string)head.Project,
          Items: items
      ));
    }

    return list;
  }
public async Task<ReviewerDecisionDto?> GetLatestReviewerDecisionAsync(int assessmentId)
{
    const string sql = @"
SELECT
  ar.review_status   AS Decision,
  ar.comments        AS Note,
  ar.reviewed_at     AS DecidedAt
FROM AssessmentReview ar
JOIN AssessmentDetail ad ON ad.detail_id = ar.detail_id
WHERE ad.assessment_id = @assessmentId
  AND ar.reviewer_role = 'Reviewer'
  AND (ar.rating IS NULL OR ar.rating = -1)   -- include special decision note
ORDER BY ar.review_id DESC
LIMIT 1;";

    var conn = _ctx.Database.GetDbConnection();
    if (conn.State != ConnectionState.Open) await conn.OpenAsync();

    var row = await conn.QueryFirstOrDefaultAsync(sql, new { assessmentId });
    if (row == null) return null;

    return new ReviewerDecisionDto(
    AssessmentId: assessmentId,
    Decision:  (string?)row.Decision,
    Note:      (string?)row.Note,
    DecidedAt: (DateTime?)row.DecidedAt
);
}

}