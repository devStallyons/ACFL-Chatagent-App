// Starter questions for an empty chat. They are sent to the agent like any typed question.

export interface Suggestion {
  category: "Sales" | "Dealers" | "Trends" | "Products";
  text: string;
}

export const suggestions: Suggestion[] = [
  { category: "Sales", text: "What were total sales last month?" },
  { category: "Dealers", text: "Which dealers have not ordered in 30 days?" },
  { category: "Trends", text: "Compare this quarter's sales with last quarter" },
  { category: "Products", text: "Show top 10 products by volume" },
];
