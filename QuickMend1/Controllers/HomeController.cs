using Microsoft.AspNetCore.Mvc;
using QuickMend1.Models;
using System.Diagnostics;

namespace QuickMend1.Controllers
{
    public class HomeController : Controller
    {
        private readonly IConfiguration _configuration;

        public HomeController(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public IActionResult Index()
        {
            return View();
        }

        [HttpGet("/monitor")]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Monitor()
        {
            var monitorUrl = _configuration["QueueMonitor:BaseUrl"];
            if (!Uri.TryCreate(monitorUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo))
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "The queue monitor service is not configured. Set QueueMonitor__BaseUrl on the account service.");

            return Redirect(uri.ToString());
        }

        public IActionResult Privacy()
        {
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }
    }
}
