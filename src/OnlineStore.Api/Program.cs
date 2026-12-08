using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OnlineStore.Api.Contracts;
using OnlineStore.Api.Data;
using OnlineStore.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

// 1. Підключення EF Core + SQLite (Scoped)
builder.Services.AddDbContext<OnlineStoreDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Default")));

// 2. Реєстрація сервісів предметної області через DI
builder.Services.AddSingleton<INotificationService, InMemoryNotificationService>();
builder.Services.AddScoped<OrderApplicationService>();

var app = builder.Build();

// Автоматичне створення/оновлення бази даних SQLite при запуску застосунку
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<OnlineStoreDbContext>();
    await db.Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

static OrderResponse MapToResponse(OrderRow row) => new(
    Id: row.Id,
    CustomerId: row.CustomerId,
    Status: row.Status,
    TotalAmount: row.Lines.Sum(l => l.UnitPrice * l.Quantity),
    ItemsCount: row.Lines.Count
);

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// 1. GET /orders (з використанням AsNoTracking, Include та фільтрації через LINQ to Entities)
app.MapGet("/orders", async (
    [FromQuery] string? status,
    OnlineStoreDbContext db,
    CancellationToken cancellationToken) =>
{
    IQueryable<OrderRow> query = db.Orders
        .AsNoTracking()
        .Include(o => o.Lines);

    if (!string.IsNullOrWhiteSpace(status))
    {
        if (!Enum.TryParse<OrderStatus>(status, ignoreCase: true, out var parsedStatus))
        {
            return Results.BadRequest(new { error = $"Невідомий статус замовлення: '{status}'." });
        }

        var normalizedStatus = parsedStatus.ToString();
        query = query.Where(o => o.Status == normalizedStatus);
    }

    var rows = await query.ToListAsync(cancellationToken);
    var response = rows.Select(MapToResponse).ToList();

    return Results.Ok(response);
});

// 2. GET /orders/{id}
app.MapGet("/orders/{id:guid}", async (
    Guid id,
    OnlineStoreDbContext db,
    CancellationToken cancellationToken) =>
{
    var row = await db.Orders
        .AsNoTracking()
        .Include(o => o.Lines)
        .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

    if (row is null)
    {
        return Results.NotFound(new { error = $"Замовлення з ID {id} не знайдено." });
    }

    return Results.Ok(MapToResponse(row));
});

// 3. POST /orders
app.MapPost("/orders", async (
    CreateOrderRequest request,
    OnlineStoreDbContext db,
    CancellationToken cancellationToken) =>
{
    if (request.CustomerId == Guid.Empty || request.Items is null || request.Items.Count == 0)
    {
        return Results.BadRequest(new { error = "Некоректні дані замовлення: вкажіть CustomerId та хоча б один товар." });
    }

    if (request.Items.Any(i => i.Quantity <= 0 || i.UnitPrice < 0))
    {
        return Results.BadRequest(new { error = "Кількість товару має бути > 0, а ціна не може бути від'ємною." });
    }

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
        var domainOrder = new Order(customer);

        foreach (var item in request.Items)
        {
            var product = new Product(item.ProductId, item.ProductName, item.UnitPrice);
            domainOrder.AddItem(product, item.Quantity);
        }

        var orderRow = new OrderRow
        {
            Id = domainOrder.Id,
            CustomerId = domainOrder.Customer.Id,
            Status = domainOrder.Status.ToString(),
            Lines = domainOrder.Items.Select(i => new OrderLineRow
            {
                Id = Guid.NewGuid(),
                OrderRowId = domainOrder.Id,
                ProductName = i.Product.Name,
                Quantity = i.Quantity,
                UnitPrice = i.Product.Price
            }).ToList()
        };

        db.Orders.Add(orderRow);
        await db.SaveChangesAsync(cancellationToken);

        return Results.Created($"/orders/{orderRow.Id}", MapToResponse(orderRow));
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// 4. POST /orders/{id}/pay
app.MapPost("/orders/{id:guid}/pay", async (
    Guid id,
    PayOrderRequest request,
    OrderApplicationService orderService,
    OnlineStoreDbContext db,
    CancellationToken cancellationToken) =>
{
    var orderRow = await db.Orders
        .Include(o => o.Lines)
        .FirstOrDefaultAsync(o => o.Id == id, cancellationToken);

    if (orderRow is null)
    {
        return Results.NotFound(new { error = $"Замовлення з ID {id} не знайдено." });
    }

    if (orderRow.Status == OrderStatus.Paid.ToString())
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
        var customer = new Customer { Id = orderRow.CustomerId, Name = "Customer", Email = "customer@example.com" };
        var domainOrder = new Order(customer) { Id = orderRow.Id };

        foreach (var line in orderRow.Lines)
        {
            domainOrder.AddItem(new Product(Guid.NewGuid(), line.ProductName, line.UnitPrice), line.Quantity);
        }

        orderService.PayOrder(domainOrder, paymentMethod);

        orderRow.Status = domainOrder.Status.ToString();
        await db.SaveChangesAsync(cancellationToken);

        return Results.Ok(MapToResponse(orderRow));
    }
    catch (InvalidOperationException ex)
    {
        return Results.Conflict(new { error = ex.Message });
    }
});

app.Run();
