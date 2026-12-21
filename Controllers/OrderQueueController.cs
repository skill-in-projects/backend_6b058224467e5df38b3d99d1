using Backend.Models;
using Backend.Services;
using Microsoft.AspNetCore.Mvc;

namespace Backend.Controllers;

/// <summary>Practice only: the order checkout and its queue (Order Relay). Public, since the practice data is made up.</summary>
[ApiController]
[Route("api/order-queue")]
public class OrderQueueController(OrderQueue queue) : ControllerBase
{
    /// <summary>GET api/order-queue/state: the stock counts, the orders with the customer's wait, and the newest jobs.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct) => Ok(await queue.StateAsync(ct));

    /// <summary>POST api/order-queue/replay: starts over and places the practice orders.</summary>
    [HttpPost("replay")]
    public async Task<IActionResult> Replay(CancellationToken ct) => Ok(await queue.ReplayAsync(ct));

    /// <summary>POST api/order-queue/orders: places one order from the checkout form.</summary>
    [HttpPost("orders")]
    public async Task<IActionResult> PlaceOrder([FromBody] OrderQueueOrderForm form, CancellationToken ct)
    {
        var sku = form.Sku?.Trim() ?? "";
        if (sku.Length == 0)
            return this.Error(new ApiError("bad_item", "Choose an item."));
        if (form.Quantity is null || form.Quantity < 1 || form.Quantity > 1000)
            return this.Error(new ApiError("bad_quantity", "The quantity must be between 1 and 1000."));
        return Ok(await queue.PlaceOrderAsync(sku, form.Quantity.Value, ct));
    }
}

public sealed record OrderQueueOrderForm(string? Sku, int? Quantity);
