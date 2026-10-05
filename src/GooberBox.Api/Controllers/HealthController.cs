using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

[ApiController]
[Route("health")]
public class HealthController : ControllerBase
{
    // GET /health  — liveness probe for the ALB/gateway and a smoke test for the pipeline.
    [HttpGet]
    public IActionResult Get() => Ok(new
    {
        status = "ok",
        service = "GooberBox.Api",
        timeUtc = DateTime.UtcNow
    });
}
