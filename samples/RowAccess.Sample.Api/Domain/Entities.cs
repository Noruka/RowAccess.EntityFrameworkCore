namespace RowAccess.Sample.Api.Domain;

// A small HR domain used only to exercise the library. RowAccess itself has no notion of companies, departments or
// employees: the company is just the context key this sample chooses.

public class Department
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public string Name { get; set; } = "";
    public List<Employee> Employees { get; set; } = [];
}

public class Employee
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public string UserId { get; set; } = "";
    public int DepartmentId { get; set; }
    public Department Department { get; set; } = null!;
    public string Name { get; set; } = "";
    public int Salary { get; set; }
    public List<Vacation> Vacations { get; set; } = [];
}

public class Vacation
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public string Reason { get; set; } = "";
    public bool IsPublic { get; set; }
}

public class Expense
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public int EmployeeId { get; set; }
    public Employee Employee { get; set; } = null!;
    public string Description { get; set; } = "";
    public int Amount { get; set; }
    public string Status { get; set; } = "";
}
