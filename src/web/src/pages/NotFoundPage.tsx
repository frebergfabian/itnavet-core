import { Link } from "react-router";
import { PageTitle } from "../components/Form";
import { sv } from "../i18n/sv";

export function NotFoundPage() {
  return (
    <>
      <PageTitle>{sv.notFound.title}</PageTitle>
      <p>{sv.notFound.body}</p>
      <Link to="/profile">{sv.notFound.back}</Link>
    </>
  );
}
