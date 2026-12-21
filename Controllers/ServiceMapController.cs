using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: the service map (Orders, Inventory, Payments). Public, since the practice data is made up.</summary>
[ApiController]
[Route("api/service-map")]
public class ServiceMapController(ServiceMap map) : ControllerBase
{
    /// <summary>GET api/service-map/state: the stock counts and every order with its trace.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct) => Ok(await map.StateAsync(ct));

    /// <summary>POST api/service-map/replay: starts over and sends the practice orders.</summary>
    [HttpPost("replay")]
    public async Task<IActionResult> Replay(CancellationToken ct) => Ok(await map.ReplayAsync(ct));

    /// <summary>POST api/service-map/orders: places one order from the order form.</summary>
    [HttpPost("orders")]
    public async Task<IActionResult> PlaceOrder([FromBody] ServiceMapOrderForm form, CancellationToken ct)
    {
        var customer = form.Customer?.Trim() ?? "";
        var sku = form.Sku?.Trim() ?? "";
        if (customer.Length == 0 || customer.Length > 80)
            return this.Error(new ApiError("bad_customer", "Enter the customer name (up to 80 characters)."));
        if (sku.Length == 0)
            return this.Error(new ApiError("bad_item", "Choose an item."));
        if (form.Quantity is null || form.Quantity < 1 || form.Quantity > 1000)
            return this.Error(new ApiError("bad_quantity", "The quantity must be between 1 and 1000."));
        return Ok(await map.PlaceOrderAsync(new OrderRequest(customer, sku, form.Quantity.Value), ct));
    }
}

public sealed record ServiceMapOrderForm(string? Customer, string? Sku, int? Quantity);
