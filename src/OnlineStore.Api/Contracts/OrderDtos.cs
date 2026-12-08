namespace OnlineStore.Api.Contracts;

public sealed record CreateOrderRequest(
    Guid CustomerId,
    string CustomerName,
    string CustomerEmail,
    string City,
    string Street,
    string Building,
    string PostalCode,
    List<OrderItemRequest> Items
);

public sealed record OrderItemRequest(
    Guid ProductId,
    string ProductName,
    decimal UnitPrice,
    int Quantity
);

public sealed record PayOrderRequest(
    string PaymentMethod, // "Card" або "BankTransfer"
    string? CardNumber = null,
    string? Iban = null
);

public sealed record OrderResponse(
    Guid Id,
    Guid CustomerId,
    string Status,
    decimal TotalAmount,
    int ItemsCount
);
