SELECT department, SUM(units) FROM items WHERE department = 'books' GROUP BY department
UNION ALL
SELECT department, SUM(units) FROM items WHERE department = 'games' GROUP BY department
ORDER BY department;
