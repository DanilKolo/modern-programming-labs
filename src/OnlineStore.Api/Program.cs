using Microsoft.AspNetCore.Mvc;
using OnlineStore.Api.Contracts;
using OnlineStore.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSingleton<INotificationService, InMemoryNotificationService>();
builder.Services.AddSingleton<InMemoryRepository<Order>>();
builder.Services.AddScoped<OrderApplicationService>();

var syncLock = new object();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

static OrderResponse MapToResponse(Order order) => new(
    Id: order.Id,
    CustomerId: order.Customer.Id,
    Status: order.Status.ToString(),
    TotalAmount: order.TotalAmount,
    ItemsCount: order.Items.Count
);

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// 1. GET /orders (з підтримкою фільтрації ?status=Paid)
app.MapGet("/orders", (
    [FromQuery] string? status,
    InMemoryRepository<Order> repository) =>
{
    lock (syncLock)
    {
        var orders = repository.GetAll().AsEnumerable();

        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!Enum.TryParse<OrderStatus>(status, ignoreCase: true, out var parsedStatus))
            {
                return Results.BadRequest(new { error = $"Невідомий статус замовлення: '{status}'." });
            }

            orders = orders.Where(o => o.Status == parsedStatus);
        }

        var response = orders.Select(MapToResponse).ToList();
        return Results.Ok(response);
    }
});

// 2. GET /orders/{id}
app.MapGet("/orders/{id:guid}", (
    Guid id,
    InMemoryRepository<Order> repository) =>
{
    lock (syncLock)
    {
        var order = repository.GetAll().FirstOrDefault(o => o.Id == id);
        if (order is null)
        {
            return Results.NotFound(new { error = $"Замовлення з ID {id} не знайдено." });
        }

        return Results.Ok(MapToResponse(order));
    }
});

// 3. POST /orders
app.MapPost("/orders", (
    CreateOrderRequest request,
    InMemoryRepository<Order> repository) =>
{
    if (request.CustomerId == Guid.Empty || request.Items is null || request.Items.Count == 0)
    {
        return Results.BadRequest(new { error = "Некоректні дані замовлення: вкажіть CustomerId та хоча б один товар." });
    }

    if (request.Items.Any(i => i.Quantity <= 0 || i.UnitPrice < 0))
    {
        return Results.BadRequest(new { error = "Кількість товару має бути > 0, а ціна не може бути від'ємною." });
    }

    lock (syncLock)
    {
        try
        {
            var address = new Address(request.City, request.Street, request.Building, request.PostalCode);
            var customer = new Customer
            {
                Id = request.CustomerId,
                Name = request.CustomerName,
                Email = request.CustomerEmail,
                ShippingAddress = address
            };
            var order = new Order(customer);

            foreach (var item in request.Items)
            {
                var product = new Product(item.ProductId, item.ProductName, item.UnitPrice);
                order.AddItem(product, item.Quantity);
            }

            repository.Add(order);

            var response = MapToResponse(order);
            return Results.Created($"/orders/{order.Id}", response);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
});

// 4. POST /orders/{id}/pay
app.MapPost("/orders/{id:guid}/pay", (
    Guid id,
    PayOrderRequest request,
    OrderApplicationService orderService,
    InMemoryRepository<Order> repository) =>
{
    lock (syncLock)
    {
        var order = repository.GetAll().FirstOrDefault(o => o.Id == id);
        if (order is null)
        {
            return Results.NotFound(new { error = $"Замовлення з ID {id} не знайдено." });
        }

        if (order.Status == OrderStatus.Paid)
        {
            return Results.Conflict(new { error = "Замовлення вже оплачено. Повторна оплата заборонена." });
        }

        IPaymentMethod paymentMethod = request.PaymentMethod?.ToLowerInvariant() switch
        {
            "card" => new CardPayment(request.CardNumber ?? "4111-XXXX-XXXX-1111"),
            "banktransfer" => new BankTransferPayment(request.Iban ?? "UA000000000000000000000000000"),
            _ => null!
        };

        if (paymentMethod is null)
        {
            return Results.BadRequest(new { error = "Непідтримуваний метод оплати. Використовуйте 'Card' або 'BankTransfer'." });
        }

        try
        {
            orderService.PayOrder(order, paymentMethod);
            return Results.Ok(MapToResponse(order));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }
});

app.Run();
